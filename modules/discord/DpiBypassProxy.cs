using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DeskLite.Modules.Discord
{
    /// <summary>
    /// Built-in zero-VPN DPI bypass HTTP CONNECT proxy using TLS ClientHello Record Fragmentation
    /// + TLS-level Happy Eyeballs (races all resolved IPs until first real ServerHello byte, skipping
    /// blackholed IPs that accept TCP SYN but drop TLS handshake, and caches the winning IP per host).
    /// Uses dedicated 256KB background threads to avoid .NET ThreadPool starvation on persistent WSS/H2 sockets.
    /// </summary>
    internal sealed class LocalDpiBypassProxy : IDisposable
    {
        private static readonly ConcurrentDictionary<string, IPAddress> _goodIpCache =
            new ConcurrentDictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);

        private TcpListener _listener;
        private volatile bool _running;
        private int _port;

        public int Port { get { return _port; } }
        public string ProxyUrl { get { return _port > 0 ? ("http://127.0.0.1:" + _port) : ""; } }

        private static void SpawnBg(ThreadStart action)
        {
            var t = new Thread(action, 256 * 1024);
            t.IsBackground = true;
            t.Start();
        }

        public bool EnsureStarted()
        {
            if (_running && _port > 0) return true;
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start(128);
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _running = true;
                SpawnBg(AcceptLoop);
                return true;
            }
            catch
            {
                _running = false;
                _port = 0;
                return false;
            }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    SpawnBg(() => HandleClient(client));
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                }
            }
        }

        private static void HandleClient(TcpClient client)
        {
            TcpClient remote = null;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 15000;
                var cs = client.GetStream();

                var hdrBuf = new byte[8192];
                int hdrLen = 0;
                int headerEnd = -1;
                while (hdrLen < hdrBuf.Length)
                {
                    int n = cs.Read(hdrBuf, hdrLen, hdrBuf.Length - hdrLen);
                    if (n <= 0) return;
                    hdrLen += n;
                    headerEnd = FindHeaderEnd(hdrBuf, hdrLen);
                    if (headerEnd >= 0) break;
                }
                if (headerEnd < 0) return;

                string hdrText = Encoding.ASCII.GetString(hdrBuf, 0, headerEnd);
                int nl = hdrText.IndexOf("\r\n", StringComparison.Ordinal);
                string reqLine = nl > 0 ? hdrText.Substring(0, nl) : hdrText;
                string[] parts = reqLine.Split(' ');
                if (parts.Length < 2) return;

                string method = parts[0];
                string target = parts[1];

                if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    string host;
                    int port = 443;
                    int colon = target.LastIndexOf(':');
                    if (colon > 0 && int.TryParse(target.Substring(colon + 1), out port))
                        host = target.Substring(0, colon).Trim('[', ']');
                    else
                        host = target.Trim('[', ']');

                    // Tell browser tunnel is open so it immediately sends TLS ClientHello
                    byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    cs.Write(ok, 0, ok.Length);
                    cs.Flush();

                    var first = new byte[16384];
                    int extra = hdrLen - headerEnd;
                    int got = 0;
                    if (extra > 0)
                    {
                        int copy = Math.Min(extra, first.Length);
                        Buffer.BlockCopy(hdrBuf, headerEnd, first, 0, copy);
                        got = copy;
                    }
                    if (got == 0)
                    {
                        got = cs.Read(first, 0, first.Length);
                        if (got <= 0) return;
                    }

                    // Ensure we have the full TLS ClientHello record before racing IPs
                    bool isTlsHello = false;
                    int fullRec = 0;
                    if (got >= 6 && first[0] == 0x16 && first[1] == 0x03 && first[5] == 0x01)
                    {
                        int recLen = (first[3] << 8) | first[4];
                        fullRec = 5 + recLen;
                        if (fullRec <= first.Length)
                        {
                            while (got < fullRec)
                            {
                                int more = cs.Read(first, got, fullRec - got);
                                if (more <= 0) break;
                                got += more;
                            }
                        }
                        if (got >= fullRec && recLen > 4)
                            isTlsHello = true;
                    }

                    byte[] firstReply;
                    int firstReplyLen;
                    remote = ConnectAndRaceFirstReply(host, port, first, got, isTlsHello, fullRec, out firstReply, out firstReplyLen);
                    if (remote == null) return;

                    var rs = remote.GetStream();
                    if (firstReply != null && firstReplyLen > 0)
                    {
                        cs.Write(firstReply, 0, firstReplyLen);
                        cs.Flush();
                    }

                    client.ReceiveTimeout = 0;
                    client.SendTimeout = 0;
                    remote.ReceiveTimeout = 0;
                    remote.SendTimeout = 0;
                    RelayBidirectional(cs, rs);
                }
                else
                {
                    Uri uri;
                    if (!Uri.TryCreate(target, UriKind.Absolute, out uri)) return;
                    remote = ConnectSingleTcp(uri.Host, uri.Port > 0 ? uri.Port : 80, 6000);
                    if (remote == null) return;
                    remote.NoDelay = true;
                    var rs = remote.GetStream();
                    rs.Write(hdrBuf, 0, hdrLen);
                    rs.Flush();
                    client.ReceiveTimeout = 0;
                    remote.ReceiveTimeout = 0;
                    RelayBidirectional(cs, rs);
                }
            }
            catch { }
            finally
            {
                try { if (remote != null) remote.Close(); } catch { }
                try { client.Close(); } catch { }
            }
        }

        private static void WriteFirstPacket(NetworkStream rs, byte[] first, int got, bool isTlsHello, int fullRec)
        {
            if (isTlsHello)
            {
                int recLen = fullRec - 5;
                const int splitAt = 2;
                int rem = recLen - splitAt;
                byte[] r1 = new byte[5 + splitAt];
                r1[0] = 0x16; r1[1] = first[1]; r1[2] = first[2];
                r1[3] = 0x00; r1[4] = (byte)splitAt;
                Buffer.BlockCopy(first, 5, r1, 5, splitAt);

                byte[] r2 = new byte[5 + rem];
                r2[0] = 0x16; r2[1] = first[1]; r2[2] = first[2];
                r2[3] = (byte)((rem >> 8) & 0xFF);
                r2[4] = (byte)(rem & 0xFF);
                Buffer.BlockCopy(first, 5 + splitAt, r2, 5, rem);

                rs.Write(r1, 0, r1.Length);
                rs.Flush();
                Thread.Sleep(8);
                rs.Write(r2, 0, r2.Length);
                if (got > fullRec)
                    rs.Write(first, fullRec, got - fullRec);
                rs.Flush();
            }
            else
            {
                rs.Write(first, 0, got);
                rs.Flush();
            }
        }

        private static TcpClient TryIpWithFirstReply(
            IPAddress ip, int port, byte[] first, int got, bool isTlsHello, int fullRec,
            int timeoutMs, out byte[] replyBuf, out int replyLen)
        {
            replyBuf = null;
            replyLen = 0;
            var tc = new TcpClient(ip.AddressFamily);
            try
            {
                tc.NoDelay = true;
                var ar = tc.BeginConnect(ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { try { tc.Close(); } catch { } return null; }
                tc.EndConnect(ar);
                tc.SendTimeout = timeoutMs;
                tc.ReceiveTimeout = timeoutMs;
                var rs = tc.GetStream();
                WriteFirstPacket(rs, first, got, isTlsHello, fullRec);
                var buf = new byte[16384];
                int n = rs.Read(buf, 0, buf.Length);
                if (n <= 0) { try { tc.Close(); } catch { } return null; }
                replyBuf = buf;
                replyLen = n;
                return tc;
            }
            catch
            {
                try { tc.Close(); } catch { }
                return null;
            }
        }

        private static TcpClient ConnectAndRaceFirstReply(
            string host, int port, byte[] first, int got, bool isTlsHello, int fullRec,
            out byte[] firstReply, out int firstReplyLen)
        {
            firstReply = null;
            firstReplyLen = 0;

            // Fast path: reuse cached live IP that previously completed TLS ServerHello
            IPAddress cachedIp;
            if (_goodIpCache.TryGetValue(host, out cachedIp))
            {
                var fast = TryIpWithFirstReply(cachedIp, port, first, got, isTlsHello, fullRec, 3000, out firstReply, out firstReplyLen);
                if (fast != null) return fast;
                IPAddress removed;
                _goodIpCache.TryRemove(host, out removed);
            }

            IPAddress[] addrs = null;
            try
            {
                var all = Dns.GetHostAddresses(host);
                var v4 = new List<IPAddress>();
                foreach (var a in all)
                {
                    if (a.AddressFamily == AddressFamily.InterNetwork)
                        v4.Add(a);
                }
                addrs = v4.Count > 0 ? v4.ToArray() : all;
            }
            catch { }

            if (addrs == null || addrs.Length == 0)
            {
                var tc = ConnectSingleTcp(host, port, 5000);
                if (tc == null) return null;
                try
                {
                    tc.NoDelay = true;
                    WriteFirstPacket(tc.GetStream(), first, got, isTlsHello, fullRec);
                    return tc;
                }
                catch { try { tc.Close(); } catch { } return null; }
            }

            if (addrs.Length == 1)
            {
                var single = TryIpWithFirstReply(addrs[0], port, first, got, isTlsHello, fullRec, 5000, out firstReply, out firstReplyLen);
                if (single != null) _goodIpCache[host] = addrs[0];
                return single;
            }

            // TLS-level Happy Eyeballs: race all IPs in parallel until the first real ServerHello arrives.
            // Blackholed IPs (e.g. 57.128.238.210) accept TCP SYN fast but stall on TLS, so the live IP wins!
            TcpClient winner = null;
            byte[] winReply = null;
            int winReplyLen = 0;
            object gate = new object();
            int pending = addrs.Length;
            var ready = new ManualResetEventSlim(false);

            foreach (var ip in addrs)
            {
                var targetIp = ip;
                SpawnBg(() =>
                {
                    try
                    {
                        byte[] rep;
                        int repLen;
                        var tc = TryIpWithFirstReply(targetIp, port, first, got, isTlsHello, fullRec, 4500, out rep, out repLen);
                        if (tc != null)
                        {
                            bool took = false;
                            lock (gate)
                            {
                                if (winner == null)
                                {
                                    winner = tc;
                                    winReply = rep;
                                    winReplyLen = repLen;
                                    took = true;
                                }
                            }
                            if (took)
                            {
                                _goodIpCache[host] = targetIp;
                                try { ready.Set(); } catch { }
                                return;
                            }
                            try { tc.Close(); } catch { }
                        }
                    }
                    catch { }
                    finally
                    {
                        if (Interlocked.Decrement(ref pending) == 0)
                        {
                            try { ready.Set(); } catch { }
                        }
                    }
                });
            }

            ready.Wait(5000);
            firstReply = winReply;
            firstReplyLen = winReplyLen;
            return winner;
        }

        private static TcpClient ConnectSingleTcp(string host, int port, int timeoutMs)
        {
            var tc = new TcpClient();
            try
            {
                var ar = tc.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { try { tc.Close(); } catch { } return null; }
                tc.EndConnect(ar);
                return tc;
            }
            catch { try { tc.Close(); } catch { } return null; }
        }

        private static void RelayBidirectional(NetworkStream a, NetworkStream b)
        {
            var done = new ManualResetEventSlim(false);
            SpawnBg(() =>
            {
                try { CopyLoop(b, a); }
                catch { }
                finally { try { done.Set(); } catch { } }
            });
            try { CopyLoop(a, b); }
            catch { }
            try { b.Close(); } catch { }
            done.Wait(2000);
        }

        private static void CopyLoop(Stream src, Stream dst)
        {
            byte[] buf = new byte[32768];
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                dst.Write(buf, 0, n);
            }
        }

        private static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 3; i < len; i++)
            {
                if (buf[i - 3] == '\r' && buf[i - 2] == '\n' && buf[i - 1] == '\r' && buf[i] == '\n')
                    return i + 1;
            }
            return -1;
        }

        public void Dispose()
        {
            _running = false;
            _port = 0;
            try { if (_listener != null) _listener.Stop(); } catch { }
            _listener = null;
        }
    }
}
