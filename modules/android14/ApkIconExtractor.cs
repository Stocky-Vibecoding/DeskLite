using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskLite
{
    // Universal Android APK icon extractor (.NET Framework 4.8, zero external tools):
    // 1) Raster icons (PNG, JPEG, WebP — including obfuscated res/* names via magic bytes + Windows WIC COM WebP decoder)
    // 2) Binary AXML Adaptive Icons (<adaptive-icon> background color + <vector> drawable paths rendered via GDI+)
    public static class ApkIconExtractor
    {
        #region Windows Imaging Component (WIC) COM Interop for native WebP decoding on Win10/11

        private static readonly Guid CLSID_WICImagingFactory = new Guid("CACAF262-9370-4615-A13B-9F5539DA4C0A");
        private static readonly Guid GUID_WICPixelFormat32bppPBGRA = new Guid("6FDDC324-4E03-4BFE-B185-3D77768DC910");

        [DllImport("ole32.dll")]
        private static extern int CreateStreamOnHGlobal(IntPtr hGlobal, bool fDeleteOnRelease, out System.Runtime.InteropServices.ComTypes.IStream ppstm);

        [ComImport, Guid("EC5EC8A9-C395-4314-9C77-54D7A935FF70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICImagingFactory
        {
            int CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string wzFilename, IntPtr pguidVendor, uint dwDesiredAccess, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
            int CreateDecoderFromStream(System.Runtime.InteropServices.ComTypes.IStream pIStream, IntPtr pguidVendor, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
            int CreateDecoderFromFileHandle(IntPtr hFile, IntPtr pguidVendor, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
            int CreateComponentInfo(ref Guid clsidComponent, out IntPtr ppIInfo);
            int CreateDecoder(ref Guid guidContainerFormat, IntPtr pguidVendor, out IWICBitmapDecoder ppIDecoder);
            int CreateEncoder(ref Guid guidContainerFormat, IntPtr pguidVendor, out IntPtr ppIEncoder);
            int CreatePalette(out IntPtr ppIPalette);
            int CreateFormatConverter(out IWICFormatConverter ppIFormatConverter);
        }

        [ComImport, Guid("9EDDE9E7-8DEE-47EA-99DF-E6FAF2ED44BF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapDecoder
        {
            int QueryCapability(System.Runtime.InteropServices.ComTypes.IStream pIStream, out uint pdwCapability);
            int Initialize(System.Runtime.InteropServices.ComTypes.IStream pIStream, uint cacheOptions);
            int GetContainerFormat(out Guid pguidContainerFormat);
            int GetDecoderInfo(out IntPtr ppIDecoderInfo);
            int CopyPalette(IntPtr pIPalette);
            int GetMetadataQueryReader(out IntPtr ppIMetadataQueryReader);
            int GetPreview(out IntPtr ppIBitmapSource);
            int GetColorContexts(uint cCount, IntPtr ppIColorContexts, out uint pcActualCount);
            int GetThumbnail(out IntPtr ppIThumbnail);
            int GetFrameCount(out uint pCount);
            int GetFrame(uint index, out IWICBitmapFrameDecode ppIBitmapFrame);
        }

        [ComImport, Guid("00000120-A8F2-4877-BA0A-FD2B6645FB94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapSource
        {
            int GetSize(out uint puiWidth, out uint puiHeight);
            int GetPixelFormat(out Guid pPixelFormat);
            int GetResolution(out double pDpiX, out double pDpiY);
            int CopyPalette(IntPtr pIPalette);
            int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, byte[] pbBuffer);
        }

        [ComImport, Guid("3B16811B-6A43-4EC9-A813-3D930C13B940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapFrameDecode : IWICBitmapSource
        {
            new int GetSize(out uint puiWidth, out uint puiHeight);
            new int GetPixelFormat(out Guid pPixelFormat);
            new int GetResolution(out double pDpiX, out double pDpiY);
            new int CopyPalette(IntPtr pIPalette);
            new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, byte[] pbBuffer);
        }

        [ComImport, Guid("00000301-A8F2-4877-BA0A-FD2B6645FB94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICFormatConverter : IWICBitmapSource
        {
            new int GetSize(out uint puiWidth, out uint puiHeight);
            new int GetPixelFormat(out Guid pPixelFormat);
            new int GetResolution(out double pDpiX, out double pDpiY);
            new int CopyPalette(IntPtr pIPalette);
            new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, byte[] pbBuffer);
            int Initialize(IWICBitmapSource pISource, ref Guid dstFormat, int dither, IntPtr pIPalette, double alphaThresholdPercent, int paletteTranslate);
        }

        private static Bitmap DecodeWithWic(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 12) return null;
            IntPtr hGlobal = IntPtr.Zero;
            System.Runtime.InteropServices.ComTypes.IStream stream = null;
            IWICImagingFactory factory = null;
            IWICBitmapDecoder decoder = null;
            IWICBitmapFrameDecode frame = null;
            IWICFormatConverter conv = null;
            try
            {
                hGlobal = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, hGlobal, bytes.Length);
                if (CreateStreamOnHGlobal(hGlobal, true, out stream) != 0 || stream == null)
                    return null;
                hGlobal = IntPtr.Zero; // stream now owns hGlobal

                Type ft = Type.GetTypeFromCLSID(CLSID_WICImagingFactory);
                if (ft == null) return null;
                factory = (IWICImagingFactory)Activator.CreateInstance(ft);
                if (factory.CreateDecoderFromStream(stream, IntPtr.Zero, 0, out decoder) != 0 || decoder == null)
                    return null;
                if (decoder.GetFrame(0, out frame) != 0 || frame == null)
                    return null;

                uint w, h;
                frame.GetSize(out w, out h);
                if (w == 0 || h == 0 || w > 4096 || h > 4096) return null;

                if (factory.CreateFormatConverter(out conv) != 0 || conv == null)
                    return null;
                Guid fmt = GUID_WICPixelFormat32bppPBGRA;
                if (conv.Initialize(frame, ref fmt, 0, IntPtr.Zero, 0.0, 0) != 0)
                    return null;

                uint stride = w * 4;
                byte[] pixels = new byte[stride * h];
                if (conv.CopyPixels(IntPtr.Zero, stride, (uint)pixels.Length, pixels) != 0)
                    return null;

                var bmp = new Bitmap((int)w, (int)h, PixelFormat.Format32bppPArgb);
                var bd = bmp.LockBits(new Rectangle(0, 0, (int)w, (int)h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    Marshal.Copy(pixels, 0, bd.Scan0, pixels.Length);
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
                return bmp;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (conv != null) try { Marshal.FinalReleaseComObject(conv); } catch { }
                if (frame != null) try { Marshal.FinalReleaseComObject(frame); } catch { }
                if (decoder != null) try { Marshal.FinalReleaseComObject(decoder); } catch { }
                if (factory != null) try { Marshal.FinalReleaseComObject(factory); } catch { }
                if (stream != null) try { Marshal.FinalReleaseComObject(stream); } catch { }
                if (hGlobal != IntPtr.Zero) try { Marshal.FreeHGlobal(hGlobal); } catch { }
            }
        }

        #endregion

        public static string ExtractToIco(string apkPath, string icoOutPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath)) return null;
                using (var zip = ZipFile.OpenRead(apkPath))
                using (var bmp = ExtractBestBitmapFromZip(zip))
                {
                    if (bmp == null) return null;
                    Directory.CreateDirectory(Path.GetDirectoryName(icoOutPath));
                    SaveBitmapAsIco(bmp, icoOutPath);
                    return icoOutPath;
                }
            }
            catch { return null; }
        }

        private static Bitmap ExtractBestBitmapFromZip(ZipArchive zip)
        {
            // 1) Scan all raster candidates (PNG / WebP / JPEG — both named and obfuscated res/*)
            byte[] bestRaster = null;
            long bestRasterScore = -1;

            // Also track adaptive-icon background color & vector drawables in res/*.xml
            Color? adaptiveBgColor = null;
            List<byte[]> vectorXmlCandidates = new List<byte[]>();

            foreach (var entry in zip.Entries)
            {
                if (entry.Length < 24 || entry.Length > 4 * 1024 * 1024) continue;
                string fn = entry.FullName.ToLowerInvariant();
                if (!fn.StartsWith("res/")) continue;

                // Skip 9-patch UI frames
                if (fn.EndsWith(".9.png")) continue;

                byte[] data = ReadEntryBytes(entry);
                if (data == null || data.Length < 16) continue;

                bool isPng = data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;
                bool isWebp = data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46 &&
                              data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50;
                bool isJpg = data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
                bool isAxml = data[0] == 0x03 && data[1] == 0x00 && data[2] == 0x08 && data[3] == 0x00;

                if (isPng || isWebp || isJpg)
                {
                    if (fn.Contains("foreground") || fn.Contains("background") || fn.Contains("monochrome") ||
                        fn.Contains("notification") || fn.Contains("splash") || fn.Contains("banner"))
                        continue;

                    long score = data.Length;
                    bool namedIcon = fn.Contains("ic_launcher") || fn.Contains("app_icon") || fn.Contains("launcher");
                    if (namedIcon) score += 2000000;
                    else if (fn.Contains("mipmap")) score += 1000000;
                    else if (fn.Contains("icon")) score += 400000;

                    if (fn.Contains("xxxhdpi")) score += 300000;
                    else if (fn.Contains("xxhdpi")) score += 220000;
                    else if (fn.Contains("xhdpi")) score += 140000;
                    else if (fn.Contains("hdpi")) score += 80000;

                    if (score > bestRasterScore)
                    {
                        // Verify square-ish icon dimensions (skip wide banners / tall backgrounds)
                        using (var testBmp = DecodeRasterBytes(data, isWebp))
                        {
                            if (testBmp != null && testBmp.Width >= 36 && testBmp.Height >= 36)
                            {
                                double ratio = (double)Math.Max(testBmp.Width, testBmp.Height) / Math.Min(testBmp.Width, testBmp.Height);
                                if (ratio <= 1.25)
                                {
                                    bestRasterScore = score + testBmp.Width * 100;
                                    bestRaster = data;
                                }
                            }
                        }
                    }
                }
                else if (isAxml && data.Length >= 80 && data.Length <= 256 * 1024)
                {
                    var elems = ParseAxmlElements(data);
                    if (elems.Count == 0) continue;
                    string rootTag = elems[0].Tag;
                    if (string.Equals(rootTag, "adaptive-icon", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var el in elems)
                        {
                            if (string.Equals(el.Tag, "color", StringComparison.OrdinalIgnoreCase) && el.Colors.ContainsKey("color"))
                            {
                                adaptiveBgColor = el.Colors["color"];
                                break;
                            }
                        }
                    }
                    else if (string.Equals(rootTag, "vector", StringComparison.OrdinalIgnoreCase))
                    {
                        vectorXmlCandidates.Add(data);
                    }
                }
            }

            // Prefer named/mipmap raster icon if found
            if (bestRaster != null)
            {
                bool isWebp = bestRaster[0] == 0x52 && bestRaster[8] == 0x57;
                using (var rawBmp = DecodeRasterBytes(bestRaster, isWebp))
                {
                    if (rawBmp != null)
                        return ResizeToIconCanvas(rawBmp, 128);
                }
            }

            // 2) Fallback / Modern Compose APKs: render best <vector> launcher drawable (+ adaptive background)
            byte[] bestVecData = null;
            int bestVecScore = -1;
            foreach (var vdata in vectorXmlCandidates)
            {
                var elems = ParseAxmlElements(vdata);
                if (elems.Count < 2) continue;
                var root = elems[0];
                float vw = root.Floats.ContainsKey("viewportWidth") ? root.Floats["viewportWidth"] : 24f;
                float vh = root.Floats.ContainsKey("viewportHeight") ? root.Floats["viewportHeight"] : 24f;
                // Launcher adaptive foregrounds are typically 108x108 (or >= 48x48), skip small 24x24 UI arrows
                int score = vdata.Length;
                if (vw >= 96f && vh >= 96f) score += 500000;
                else if (vw >= 48f && vh >= 48f) score += 100000;
                else if (vw <= 24f && vh <= 24f) score -= 50000;
                if (score > bestVecScore)
                {
                    bestVecScore = score;
                    bestVecData = vdata;
                }
            }

            if (bestVecData != null)
            {
                var vecBmp = RenderVectorXmlToBitmap(bestVecData, adaptiveBgColor, 128);
                if (vecBmp != null) return vecBmp;
            }

            return null;
        }

        private static Bitmap DecodeRasterBytes(byte[] data, bool isWebp)
        {
            if (isWebp)
                return DecodeWithWic(data);
            try
            {
                using (var ms = new MemoryStream(data))
                using (var tmp = new Bitmap(ms))
                    return new Bitmap(tmp);
            }
            catch
            {
                return DecodeWithWic(data);
            }
        }

        private static Bitmap ResizeToIconCanvas(Bitmap src, int size)
        {
            var dst = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, 0, 0, size, size);
            }
            return dst;
        }

        private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
        {
            try
            {
                using (var s = entry.Open())
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            catch { return null; }
        }

        // ==================== BINARY AXML PARSER ====================

        private class AxmlElement
        {
            public string Tag = "";
            public Dictionary<string, string> Strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, float> Floats = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, Color> Colors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        }

        private static List<AxmlElement> ParseAxmlElements(byte[] data)
        {
            var elems = new List<AxmlElement>();
            var pool = new List<string>();
            int pos = 8;
            while (pos + 8 <= data.Length)
            {
                ushort ctype = BitConverter.ToUInt16(data, pos);
                uint csz = BitConverter.ToUInt32(data, pos + 4);
                if (csz < 8 || pos + csz > data.Length) break;

                if (ctype == 0x0001 && pos + 28 <= data.Length) // RES_STRING_POOL_TYPE
                {
                    uint scount = BitConverter.ToUInt32(data, pos + 8);
                    uint flags = BitConverter.ToUInt32(data, pos + 16);
                    uint sstart = BitConverter.ToUInt32(data, pos + 20);
                    bool utf8 = (flags & (1u << 8)) != 0;
                    for (int i = 0; i < scount && pos + 28 + i * 4 + 4 <= data.Length; i++)
                    {
                        uint off = BitConverter.ToUInt32(data, pos + 28 + i * 4);
                        int p = pos + (int)sstart + (int)off;
                        if (p < 0 || p >= data.Length) { pool.Add(""); continue; }
                        try
                        {
                            if (utf8)
                            {
                                int u16 = data[p++];
                                if ((u16 & 0x80) != 0 && p < data.Length) p++;
                                int u8 = data[p++];
                                if ((u8 & 0x80) != 0 && p < data.Length) u8 = ((u8 & 0x7F) << 8) | data[p++];
                                if (p + u8 <= data.Length) pool.Add(Encoding.UTF8.GetString(data, p, u8));
                                else pool.Add("");
                            }
                            else
                            {
                                int slen = BitConverter.ToUInt16(data, p); p += 2;
                                if ((slen & 0x8000) != 0 && p + 2 <= data.Length) { slen = ((slen & 0x7FFF) << 16) | BitConverter.ToUInt16(data, p); p += 2; }
                                int blen = slen * 2;
                                if (p + blen <= data.Length) pool.Add(Encoding.Unicode.GetString(data, p, blen));
                                else pool.Add("");
                            }
                        }
                        catch { pool.Add(""); }
                    }
                }
                else if (ctype == 0x0102 && pos + 36 <= data.Length) // START_ELEMENT
                {
                    int nameIdx = BitConverter.ToInt32(data, pos + 20);
                    ushort attrStart = BitConverter.ToUInt16(data, pos + 24);
                    ushort attrSz = BitConverter.ToUInt16(data, pos + 26);
                    ushort attrCnt = BitConverter.ToUInt16(data, pos + 28);
                    var el = new AxmlElement { Tag = (nameIdx >= 0 && nameIdx < pool.Count) ? pool[nameIdx] : "" };
                    int ap = pos + 16 + attrStart;
                    for (int i = 0; i < attrCnt && ap + 20 <= data.Length; i++)
                    {
                        int aName = BitConverter.ToInt32(data, ap + 4);
                        byte tvType = data[ap + 15];
                        uint tvData = BitConverter.ToUInt32(data, ap + 16);
                        string aname = (aName >= 0 && aName < pool.Count) ? pool[aName] : "";
                        if (!string.IsNullOrEmpty(aname))
                        {
                            if (tvType == 3 && tvData < (uint)pool.Count)
                                el.Strings[aname] = pool[(int)tvData];
                            else if (tvType == 4)
                                el.Floats[aname] = BitConverter.ToSingle(data, ap + 16);
                            else if (tvType >= 0x1C && tvType <= 0x1F)
                            {
                                int a = (int)((tvData >> 24) & 0xFF);
                                if (tvType == 0x1D || tvType == 0x1F) a = 255;
                                el.Colors[aname] = Color.FromArgb(a, (int)((tvData >> 16) & 0xFF), (int)((tvData >> 8) & 0xFF), (int)(tvData & 0xFF));
                            }
                        }
                        ap += attrSz;
                    }
                    elems.Add(el);
                }

                pos += (int)csz;
            }
            return elems;
        }

        // ==================== VECTOR DRAWABLE RENDERER ====================

        private static Bitmap RenderVectorXmlToBitmap(byte[] vecAxml, Color? bgColor, int size)
        {
            try
            {
                var elems = ParseAxmlElements(vecAxml);
                if (elems.Count == 0) return null;
                var root = elems[0];
                float vw = root.Floats.ContainsKey("viewportWidth") ? root.Floats["viewportWidth"] : 108f;
                float vh = root.Floats.ContainsKey("viewportHeight") ? root.Floats["viewportHeight"] : 108f;
                if (vw <= 1f || vh <= 1f) { vw = 108f; vh = 108f; }

                // Adaptive icons use 108x108 canvas with 72x72 safe center zone (18px inset on each side)
                bool isAdaptiveCanvas = Math.Abs(vw - 108f) < 2f && Math.Abs(vh - 108f) < 2f;

                var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);

                    // Draw sleek rounded-square adaptive icon badge
                    Color bg = bgColor ?? Color.FromArgb(255, 24, 28, 38);
                    using (var clipPath = CreateRoundedRect(new RectangleF(4, 4, size - 8, size - 8), size * 0.22f))
                    {
                        using (var br = new SolidBrush(bg))
                            g.FillPath(br, clipPath);
                        g.SetClip(clipPath);

                        if (isAdaptiveCanvas)
                        {
                            // Crop slightly inward (14px margin on 108px viewport) so icon fills Windows tile nicely
                            float crop = 14f;
                            float scale = (size - 8f) / (vw - crop * 2f);
                            g.TranslateTransform(4f - crop * scale, 4f - crop * scale);
                            g.ScaleTransform(scale, scale);
                        }
                        else
                        {
                            float pad = size * 0.12f;
                            float scale = Math.Min((size - pad * 2f) / vw, (size - pad * 2f) / vh);
                            g.TranslateTransform((size - vw * scale) / 2f, (size - vh * scale) / 2f);
                            g.ScaleTransform(scale, scale);
                        }

                        bool drewAny = false;
                        foreach (var el in elems)
                        {
                            if (!string.Equals(el.Tag, "path", StringComparison.OrdinalIgnoreCase)) continue;
                            string pd;
                            if (!el.Strings.TryGetValue("pathData", out pd) || string.IsNullOrWhiteSpace(pd)) continue;

                            using (var gp = ParseSvgPath(pd))
                            {
                                if (gp == null || gp.PointCount == 0) continue;
                                drewAny = true;
                                if (el.Colors.ContainsKey("fillColor") && el.Colors["fillColor"].A > 0)
                                {
                                    using (var fb = new SolidBrush(el.Colors["fillColor"]))
                                        g.FillPath(fb, gp);
                                }
                                if (el.Colors.ContainsKey("strokeColor") && el.Colors["strokeColor"].A > 0)
                                {
                                    float sw = el.Floats.ContainsKey("strokeWidth") ? el.Floats["strokeWidth"] : 1f;
                                    if (sw > 0f)
                                    {
                                        using (var pen = new Pen(el.Colors["strokeColor"], sw) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                                            g.DrawPath(pen, gp);
                                    }
                                }
                            }
                        }

                        if (!drewAny) { bmp.Dispose(); return null; }
                    }
                }
                return bmp;
            }
            catch { return null; }
        }

        private static GraphicsPath CreateRoundedRect(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = radius * 2f;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        private static GraphicsPath ParseSvgPath(string d)
        {
            var gp = new GraphicsPath { FillMode = FillMode.Winding };
            int i = 0, len = d.Length;
            float cx = 0, cy = 0, sx = 0, sy = 0, lastCtrlX = 0, lastCtrlY = 0;
            char cmd = '\0', prevCmd = '\0';

            Func<bool> skipSep = () =>
            {
                while (i < len && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++;
                return i < len;
            };

            Func<bool> hasNum = () =>
            {
                skipSep();
                if (i >= len) return false;
                char c = d[i];
                return char.IsDigit(c) || c == '-' || c == '+' || c == '.';
            };

            Func<float> nextNum = () =>
            {
                skipSep();
                int start = i;
                if (i < len && (d[i] == '-' || d[i] == '+')) i++;
                bool seenDot = false;
                while (i < len)
                {
                    char c = d[i];
                    if (char.IsDigit(c)) { i++; continue; }
                    if (c == '.' && !seenDot) { seenDot = true; i++; continue; }
                    if ((c == 'e' || c == 'E') && i > start)
                    {
                        i++;
                        if (i < len && (d[i] == '-' || d[i] == '+')) i++;
                        continue;
                    }
                    break;
                }
                float val;
                float.TryParse(d.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out val);
                return val;
            };

            while (skipSep())
            {
                if (char.IsLetter(d[i])) { cmd = d[i++]; }
                else if (cmd == '\0') break;

                bool rel = char.IsLower(cmd);
                char u = char.ToUpperInvariant(cmd);

                switch (u)
                {
                    case 'M':
                        {
                            bool first = true;
                            while (hasNum())
                            {
                                float x = nextNum(), y = nextNum();
                                if (rel) { x += cx; y += cy; }
                                if (first) { gp.StartFigure(); sx = cx = x; sy = cy = y; first = false; }
                                else { gp.AddLine(cx, cy, x, y); cx = x; cy = y; }
                            }
                            lastCtrlX = cx; lastCtrlY = cy;
                            cmd = rel ? 'l' : 'L';
                            break;
                        }
                    case 'L':
                        while (hasNum())
                        {
                            float x = nextNum(), y = nextNum();
                            if (rel) { x += cx; y += cy; }
                            gp.AddLine(cx, cy, x, y);
                            cx = x; cy = y;
                        }
                        lastCtrlX = cx; lastCtrlY = cy;
                        break;
                    case 'H':
                        while (hasNum())
                        {
                            float x = nextNum();
                            if (rel) x += cx;
                            gp.AddLine(cx, cy, x, cy);
                            cx = x;
                        }
                        lastCtrlX = cx; lastCtrlY = cy;
                        break;
                    case 'V':
                        while (hasNum())
                        {
                            float y = nextNum();
                            if (rel) y += cy;
                            gp.AddLine(cx, cy, cx, y);
                            cy = y;
                        }
                        lastCtrlX = cx; lastCtrlY = cy;
                        break;
                    case 'C':
                        while (hasNum())
                        {
                            float x1 = nextNum(), y1 = nextNum(), x2 = nextNum(), y2 = nextNum(), x = nextNum(), y = nextNum();
                            if (rel) { x1 += cx; y1 += cy; x2 += cx; y2 += cy; x += cx; y += cy; }
                            gp.AddBezier(cx, cy, x1, y1, x2, y2, x, y);
                            lastCtrlX = x2; lastCtrlY = y2; cx = x; cy = y;
                        }
                        break;
                    case 'S':
                        while (hasNum())
                        {
                            float x1 = (prevCmd == 'C' || prevCmd == 'S') ? (2 * cx - lastCtrlX) : cx;
                            float y1 = (prevCmd == 'C' || prevCmd == 'S') ? (2 * cy - lastCtrlY) : cy;
                            float x2 = nextNum(), y2 = nextNum(), x = nextNum(), y = nextNum();
                            if (rel) { x2 += cx; y2 += cy; x += cx; y += cy; }
                            gp.AddBezier(cx, cy, x1, y1, x2, y2, x, y);
                            lastCtrlX = x2; lastCtrlY = y2; cx = x; cy = y;
                            prevCmd = 'S';
                        }
                        break;
                    case 'Q':
                        while (hasNum())
                        {
                            float qx = nextNum(), qy = nextNum(), x = nextNum(), y = nextNum();
                            if (rel) { qx += cx; qy += cy; x += cx; y += cy; }
                            float c1x = cx + 2f / 3f * (qx - cx), c1y = cy + 2f / 3f * (qy - cy);
                            float c2x = x + 2f / 3f * (qx - x), c2y = y + 2f / 3f * (qy - y);
                            gp.AddBezier(cx, cy, c1x, c1y, c2x, c2y, x, y);
                            lastCtrlX = qx; lastCtrlY = qy; cx = x; cy = y;
                        }
                        break;
                    case 'T':
                        while (hasNum())
                        {
                            float qx = (prevCmd == 'Q' || prevCmd == 'T') ? (2 * cx - lastCtrlX) : cx;
                            float qy = (prevCmd == 'Q' || prevCmd == 'T') ? (2 * cy - lastCtrlY) : cy;
                            float x = nextNum(), y = nextNum();
                            if (rel) { x += cx; y += cy; }
                            float c1x = cx + 2f / 3f * (qx - cx), c1y = cy + 2f / 3f * (qy - cy);
                            float c2x = x + 2f / 3f * (qx - x), c2y = y + 2f / 3f * (qy - y);
                            gp.AddBezier(cx, cy, c1x, c1y, c2x, c2y, x, y);
                            lastCtrlX = qx; lastCtrlY = qy; cx = x; cy = y;
                            prevCmd = 'T';
                        }
                        break;
                    case 'A':
                        while (hasNum())
                        {
                            nextNum(); nextNum(); nextNum(); nextNum(); nextNum();
                            float x = nextNum(), y = nextNum();
                            if (rel) { x += cx; y += cy; }
                            gp.AddLine(cx, cy, x, y);
                            cx = x; cy = y;
                        }
                        lastCtrlX = cx; lastCtrlY = cy;
                        break;
                    case 'Z':
                        gp.CloseFigure();
                        cx = sx; cy = sy;
                        lastCtrlX = cx; lastCtrlY = cy;
                        break;
                    default:
                        i++;
                        break;
                }
                prevCmd = u;
            }
            return gp;
        }

        // Saves crisp 64x64 + 128x128 PNG-in-ICO (supported natively by Windows Vista/10/11 Explorer & Start Menu)
        public static void SaveBitmapAsIco(Bitmap src, string outPath)
        {
            int[] sizes = { 64, 128 };
            var pngs = new List<byte[]>();
            foreach (int sz in sizes)
            {
                using (var r = ResizeToIconCanvas(src, sz))
                using (var ms = new MemoryStream())
                {
                    r.Save(ms, ImageFormat.Png);
                    pngs.Add(ms.ToArray());
                }
            }

            using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write((short)0);
                bw.Write((short)1);
                bw.Write((short)sizes.Length);

                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    int sz = sizes[i];
                    bw.Write((byte)(sz >= 256 ? 0 : sz));
                    bw.Write((byte)(sz >= 256 ? 0 : sz));
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((short)1);
                    bw.Write((short)32);
                    bw.Write(pngs[i].Length);
                    bw.Write(offset);
                    offset += pngs[i].Length;
                }
                for (int i = 0; i < pngs.Count; i++)
                    bw.Write(pngs[i]);
            }
        }

        public static string LoadIcoAsDataUri(string icoPath)
        {
            try
            {
                if (string.IsNullOrEmpty(icoPath) || !File.Exists(icoPath)) return "";
                byte[] raw = File.ReadAllBytes(icoPath);
                // Extract first PNG payload embedded inside our ICO (offset stored at byte 18, length at byte 14)
                if (raw.Length > 26 && raw[0] == 0 && raw[2] == 1)
                {
                    int len = BitConverter.ToInt32(raw, 14);
                    int off = BitConverter.ToInt32(raw, 18);
                    if (off >= 22 && len > 8 && off + len <= raw.Length &&
                        raw[off] == 0x89 && raw[off + 1] == 0x50)
                    {
                        return "data:image/png;base64," + Convert.ToBase64String(raw, off, len);
                    }
                }
                using (var ico = new Icon(icoPath, 64, 64))
                using (var bmp = ico.ToBitmap())
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                }
            }
            catch { return ""; }
        }
    }
}
