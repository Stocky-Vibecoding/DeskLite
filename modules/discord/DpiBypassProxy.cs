using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DeskLite.Modules.Discord
{
    /// <summary>
    /// Built-in zero-VPN DPI bypass HTTP CONNECT proxy using TLS ClientHello Record Fragmentation.
    /// Splits the initial TLS Handshake record into 2 valid TLS records (2 bytes + remainder) with TCP_NODELAY,
    /// bypassing SNI-based ISP DPI without requiring any external VPN or third-party binaries.
    /// </summary>
    internal sealed class LocalDpiBypassProxy : IDisposable
    {
        private TcpListener _listener;
        private volatile bool _running;
        private int _port;

        public int Port { get { return _port; } }
        public string ProxyUrl { get { return _port > 0 ? ("http://127.0.0.1:" + _port) : ""; } }

        public bool EnsureStarted()
        {
            if (_running && _port > 0) return true;
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start(64);
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _running = true;
                ThreadPool.QueueUserWorkItem(_ => AcceptLoop());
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
                    ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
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

                // Read HTTP request header until \r\n\r\n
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

                    remote = ConnectWithTimeout(host, port, 6000);
                    if (remote == null)
                    {
                        byte[] err = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\n\r\n");
                        cs.Write(err, 0, err.Length);
                        return;
                    }
                    remote.NoDelay = true;
                    var rs = remote.GetStream();

                    byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    cs.Write(ok, 0, ok.Length);

                    // Read first TLS packet (ClientHello) and apply TLS Record Fragmentation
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

                    if (got >= 6 && first[0] == 0x16 && first[1] == 0x03 && first[5] == 0x01)
                    {
                        int recLen = (first[3] << 8) | first[4];
                        int fullRec = 5 + recLen;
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
                        {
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
                    else
                    {
                        rs.Write(first, 0, got);
                        rs.Flush();
                    }

                    client.ReceiveTimeout = 0;
                    client.SendTimeout = 0;
                    remote.ReceiveTimeout = 0;
                    remote.SendTimeout = 0;
                    RelayBidirectional(cs, rs);
                }
                else
                {
                    // Plain HTTP fallback
                    Uri uri;
                    if (!Uri.TryCreate(target, UriKind.Absolute, out uri)) return;
                    remote = ConnectWithTimeout(uri.Host, uri.Port > 0 ? uri.Port : 80, 6000);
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

        private static TcpClient ConnectWithTimeout(string host, int port, int timeoutMs)
        {
            IPAddress[] addrs = null;
            try
            {
                var all = Dns.GetHostAddresses(host);
                var v4 = new System.Collections.Generic.List<IPAddress>();
                foreach (var a in all)
                {
                    if (a.AddressFamily == AddressFamily.InterNetwork)
                        v4.Add(a);
                }
                addrs = v4.Count > 0 ? v4.ToArray() : all;
            }
            catch { }

            if (addrs == null || addrs.Length <= 1)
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

            // Happy Eyeballs: race all resolved IPs in parallel and pick the first live unblocked IP
            TcpClient winner = null;
            object gate = new object();
            int pending = addrs.Length;
            using (var ready = new ManualResetEventSlim(false))
            {
                foreach (var ip in addrs)
                {
                    var targetIp = ip;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        var tc = new TcpClient(targetIp.AddressFamily);
                        try
                        {
                            var ar = tc.BeginConnect(targetIp, port, null, null);
                            if (ar.AsyncWaitHandle.WaitOne(timeoutMs))
                            {
                                tc.EndConnect(ar);
                                bool took = false;
                                lock (gate)
                                {
                                    if (winner == null) { winner = tc; took = true; }
                                }
                                if (took) { ready.Set(); return; }
                            }
                        }
                        catch { }
                        try { tc.Close(); } catch { }
                        if (Interlocked.Decrement(ref pending) == 0) ready.Set();
                    });
                }
                ready.Wait(timeoutMs);
            }
            return winner;
        }

        private static void RelayBidirectional(NetworkStream a, NetworkStream b)
        {
            using (var done = new ManualResetEventSlim(false))
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { CopyLoop(b, a); }
                    catch { }
                    finally { done.Set(); }
                });
                try { CopyLoop(a, b); }
                catch { }
                try { b.Close(); } catch { }
                done.Wait(2000);
            }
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
