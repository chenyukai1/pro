using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace PROChineseOverlay.Core;

public enum OcrBackend
{
    RapidOcrV4,
    WindowsWinRt
}

public sealed record OverlayLabelItem(
    double X,
    double Y,
    double Width,
    double Height,
    string OriginalText,
    string TranslatedText,
    byte BgR,
    byte BgG,
    byte BgB,
    byte FgR,
    byte FgG,
    byte FgB);

public sealed record OcrFrameResult(
    bool SkippedUnchanged,
    long ElapsedMs,
    IReadOnlyList<OverlayLabelItem> Items,
    bool HasMore = false);

/// <summary>
/// 双引擎离线 OCR 服务：
/// - RapidOCR (PP-OCRv4)：默认推荐，无需 Windows 语言包，小分辨率游戏像素字识别率极高
/// - Windows WinRT OCR：超低延迟备用引擎
/// </summary>
public sealed class ScreenOcrService : IDisposable
{
    private readonly OcrEngine? _winRtEngine;
    private readonly RapidOcrClient _rapidClient = new();
    private ulong _lastFrameHash;
    private int _lastWidth;
    private int _lastHeight;

    public OcrBackend Backend { get; set; } = OcrBackend.RapidOcrV4;
    public string WinRtLanguageName { get; }

    public string ActiveEngineDisplayName => Backend == OcrBackend.RapidOcrV4
        ? (_rapidClient.IsReady ? "RapidOCR PP-OCRv4" : $"RapidOCR ({_rapidClient.StatusMessage})")
        : $"WinRT ({WinRtLanguageName})";

    public ScreenOcrService()
    {
        var langs = OcrEngine.AvailableRecognizerLanguages;
        var preferred =
            langs.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            ?? langs.FirstOrDefault(l => l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            ?? langs.FirstOrDefault();

        if (preferred != null)
        {
            _winRtEngine = OcrEngine.TryCreateFromLanguage(preferred);
            WinRtLanguageName = $"{preferred.DisplayName} ({preferred.LanguageTag})";
        }
        else
        {
            _winRtEngine = OcrEngine.TryCreateFromUserProfileLanguages();
            WinRtLanguageName = _winRtEngine?.RecognizerLanguage.DisplayName ?? "未安装";
        }
    }

    public Task<bool> WarmupAsync()
    {
        if (Backend == OcrBackend.RapidOcrV4)
            return _rapidClient.EnsureStartedAsync();
        return Task.FromResult(_winRtEngine != null);
    }

    public void InvalidateFrameCache()
    {
        _lastFrameHash = 0;
    }

    public async Task<OcrFrameResult> CaptureAndTranslateAsync(
        IntPtr gameHwnd,
        NativeMethods.RECT clientScreenRect,
        TranslationEngine engine,
        double upscaleFactor = 0,
        bool force = false)
    {
        var sw = Stopwatch.StartNew();

        int srcW = clientScreenRect.Width;
        int srcH = clientScreenRect.Height;
        if (srcW < 50 || srcH < 50)
        {
            return new OcrFrameResult(false, 0, Array.Empty<OverlayLabelItem>());
        }

        // RapidOCR PP-OCRv4 本身对 8~10px 小字召回极强，默认 1.0x 原图最快最准；WinRT 小窗需 2.5x 放大
        double effectiveScale = upscaleFactor;
        if (effectiveScale <= 0)
        {
            effectiveScale = Backend == OcrBackend.RapidOcrV4
                ? 1.0
                : (srcW <= 950 ? 2.5 : (srcW <= 1350 ? 2.0 : 1.5));
        }

        if (srcW * effectiveScale > 2400)
        {
            effectiveScale = Math.Max(1.0, 2400.0 / srcW);
        }

        int dstW = Math.Max(1, (int)Math.Round(srcW * effectiveScale));
        int dstH = Math.Max(1, (int)Math.Round(srcH * effectiveScale));

        byte[]? bgra = CaptureClientBgra(gameHwnd, srcW, srcH, dstW, dstH);
        if (bgra == null)
        {
            return new OcrFrameResult(false, sw.ElapsedMilliseconds, Array.Empty<OverlayLabelItem>());
        }

        ulong frameHash = ComputeFastHash(bgra, dstW, dstH);
        if (!force && frameHash == _lastFrameHash && dstW == _lastWidth && dstH == _lastHeight)
        {
            return new OcrFrameResult(true, sw.ElapsedMilliseconds, Array.Empty<OverlayLabelItem>());
        }

        _lastFrameHash = frameHash;
        _lastWidth = dstW;
        _lastHeight = dstH;

        var items = new List<OverlayLabelItem>();
        bool hasMore = false;

        if (Backend == OcrBackend.RapidOcrV4)
        {
            var (boxes, more) = await _rapidClient.RecognizeBgraAsync(bgra, dstW, dstH);
            hasMore = more;
            foreach (var box in boxes)
            {
                if (engine.TryTranslate(box.Text, out var zh))
                {
                    var (bgR, bgG, bgB, fgR, fgG, fgB) = SampleBoxColors(bgra, dstW, dstH, box.X, box.Y, box.W, box.H);
                    items.Add(new OverlayLabelItem(
                        X: box.X / effectiveScale,
                        Y: box.Y / effectiveScale,
                        Width: box.W / effectiveScale,
                        Height: box.H / effectiveScale,
                        OriginalText: box.Text,
                        TranslatedText: zh,
                        BgR: bgR,
                        BgG: bgG,
                        BgB: bgB,
                        FgR: fgR,
                        FgG: fgG,
                        FgB: fgB));
                }
            }
        }
        else if (_winRtEngine != null)
        {
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                dstW,
                dstH,
                BitmapAlphaMode.Premultiplied);

            var ocrResult = await _winRtEngine.RecognizeAsync(bitmap);
            foreach (var line in ocrResult.Lines)
            {
                foreach (var seg in SplitLineIntoSegments(line))
                {
                    if (engine.TryTranslate(seg.Text, out var zh))
                    {
                        var (bgR, bgG, bgB, fgR, fgG, fgB) = SampleBoxColors(bgra, dstW, dstH, seg.X, seg.Y, seg.Width, seg.Height);
                        items.Add(new OverlayLabelItem(
                            X: seg.X / effectiveScale,
                            Y: seg.Y / effectiveScale,
                            Width: seg.Width / effectiveScale,
                            Height: seg.Height / effectiveScale,
                            OriginalText: seg.Text,
                            TranslatedText: zh,
                            BgR: bgR,
                            BgG: bgG,
                            BgB: bgB,
                            FgR: fgR,
                            FgG: fgG,
                            FgB: fgB));
                    }
                }
            }
        }

        sw.Stop();
        if (hasMore)
        {
            // 若本帧还有剩余未识别的新框，不锁定帧哈希，让下一帧 50ms 后无缝补齐
            _lastFrameHash = 0;
        }
        return new OcrFrameResult(false, sw.ElapsedMilliseconds, items, hasMore);
    }

    private readonly record struct TextSegment(string Text, double X, double Y, double Width, double Height);

    private static List<TextSegment> SplitLineIntoSegments(OcrLine line)
    {
        var result = new List<TextSegment>();
        var words = line.Words;
        if (words == null || words.Count == 0) return result;

        var group = new List<OcrWord> { words[0] };
        for (int i = 1; i < words.Count; i++)
        {
            var prev = words[i - 1].BoundingRect;
            var curr = words[i].BoundingRect;
            double gap = curr.X - (prev.X + prev.Width);
            double avgHeight = (prev.Height + curr.Height) * 0.5;

            if (gap > Math.Max(14.0, avgHeight * 1.15))
            {
                result.Add(BuildSegment(group));
                group.Clear();
            }
            group.Add(words[i]);
        }

        if (group.Count > 0)
            result.Add(BuildSegment(group));

        return result;
    }

    private static TextSegment BuildSegment(List<OcrWord> words)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        for (int i = 0; i < words.Count; i++)
        {
            var r = words[i].BoundingRect;
            if (r.X < minX) minX = r.X;
            if (r.Y < minY) minY = r.Y;
            if (r.X + r.Width > maxX) maxX = r.X + r.Width;
            if (r.Y + r.Height > maxY) maxY = r.Y + r.Height;
        }

        var text = string.Join(" ", words.Select(w => w.Text));
        return new TextSegment(text, minX, minY, maxX - minX, maxY - minY);
    }

    private static byte[]? CaptureClientBgra(IntPtr gameHwnd, int srcW, int srcH, int dstW, int dstH)
    {
        IntPtr windowDc = NativeMethods.GetDC(gameHwnd);
        if (windowDc == IntPtr.Zero) return null;

        IntPtr srcDc = IntPtr.Zero;
        IntPtr srcBmp = IntPtr.Zero;
        IntPtr oldSrcBmp = IntPtr.Zero;

        IntPtr dstDc = IntPtr.Zero;
        IntPtr dstBmp = IntPtr.Zero;
        IntPtr oldDstBmp = IntPtr.Zero;

        try
        {
            srcDc = NativeMethods.CreateCompatibleDC(windowDc);
            srcBmp = NativeMethods.CreateCompatibleBitmap(windowDc, srcW, srcH);
            oldSrcBmp = NativeMethods.SelectObject(srcDc, srcBmp);

            bool ok = NativeMethods.PrintWindow(
                gameHwnd,
                srcDc,
                NativeMethods.PW_CLIENTONLY | NativeMethods.PW_RENDERFULLCONTENT);

            if (!ok)
            {
                ok = NativeMethods.BitBlt(
                    srcDc, 0, 0, srcW, srcH,
                    windowDc, 0, 0, NativeMethods.SRCCOPY);
            }

            if (!ok) return null;

            IntPtr readDc = srcDc;
            IntPtr readBmp = srcBmp;

            if (dstW != srcW || dstH != srcH)
            {
                dstDc = NativeMethods.CreateCompatibleDC(windowDc);
                dstBmp = NativeMethods.CreateCompatibleBitmap(windowDc, dstW, dstH);
                oldDstBmp = NativeMethods.SelectObject(dstDc, dstBmp);
                NativeMethods.SetStretchBltMode(dstDc, NativeMethods.HALFTONE);
                NativeMethods.StretchBlt(
                    dstDc, 0, 0, dstW, dstH,
                    srcDc, 0, 0, srcW, srcH,
                    NativeMethods.SRCCOPY);
                readDc = dstDc;
                readBmp = dstBmp;
            }

            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = dstW;
            bmi.bmiHeader.biHeight = -dstH;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;

            var buffer = new byte[dstW * dstH * 4];
            int scanLines = NativeMethods.GetDIBits(
                readDc, readBmp, 0, (uint)dstH, buffer, ref bmi, NativeMethods.DIB_RGB_COLORS);

            if (scanLines == 0) return null;

            for (int i = 3; i < buffer.Length; i += 4)
            {
                buffer[i] = 255;
            }

            return buffer;
        }
        finally
        {
            if (oldDstBmp != IntPtr.Zero) NativeMethods.SelectObject(dstDc, oldDstBmp);
            if (dstBmp != IntPtr.Zero) NativeMethods.DeleteObject(dstBmp);
            if (dstDc != IntPtr.Zero) NativeMethods.DeleteDC(dstDc);

            if (oldSrcBmp != IntPtr.Zero) NativeMethods.SelectObject(srcDc, oldSrcBmp);
            if (srcBmp != IntPtr.Zero) NativeMethods.DeleteObject(srcBmp);
            if (srcDc != IntPtr.Zero) NativeMethods.DeleteDC(srcDc);

            NativeMethods.ReleaseDC(gameHwnd, windowDc);
        }
    }

    private static ulong ComputeFastHash(byte[] bgra, int width, int height)
    {
        ulong hash = 14695981039346656037UL;
        int stepX = Math.Max(8, width / 64);
        int stepY = Math.Max(8, height / 36);

        for (int y = 0; y < height; y += stepY)
        {
            int rowOffset = y * width * 4;
            for (int x = 0; x < width; x += stepX)
            {
                int idx = rowOffset + x * 4;
                hash ^= bgra[idx];
                hash *= 1099511628211UL;
                hash ^= bgra[idx + 1];
                hash *= 1099511628211UL;
                hash ^= bgra[idx + 2];
                hash *= 1099511628211UL;
            }
        }

        return hash;
    }

    /// <summary>
    /// 极速采样文本框外沿周边背景色（中位数抗噪）与框内原文字主色，使覆盖块无缝融入游戏原 UI。
    /// </summary>
    private static (byte BgR, byte BgG, byte BgB, byte FgR, byte FgG, byte FgB) SampleBoxColors(
        byte[] bgra, int imgW, int imgH, double bx, double by, double bw, double bh)
    {
        int x0 = Math.Clamp((int)Math.Round(bx), 0, imgW - 1);
        int y0 = Math.Clamp((int)Math.Round(by), 0, imgH - 1);
        int x1 = Math.Clamp((int)Math.Round(bx + bw), x0 + 1, imgW);
        int y1 = Math.Clamp((int)Math.Round(by + bh), y0 + 1, imgH);

        var bgRs = new List<byte>(64);
        var bgGs = new List<byte>(64);
        var bgBs = new List<byte>(64);

        // 沿外沿 1~2px 采样周边背景（上沿、下沿、左沿、右沿）
        int topY = Math.Max(0, y0 - 1);
        int botY = Math.Min(imgH - 1, y1);
        int stepX = Math.Max(1, (x1 - x0) / 16);
        for (int x = x0; x < x1; x += stepX)
        {
            AddPixel(bgra, imgW, x, topY, bgRs, bgGs, bgBs);
            AddPixel(bgra, imgW, x, botY, bgRs, bgGs, bgBs);
        }

        int leftX = Math.Max(0, x0 - 1);
        int rightX = Math.Min(imgW - 1, x1);
        int stepY = Math.Max(1, (y1 - y0) / 8);
        for (int y = y0; y < y1; y += stepY)
        {
            AddPixel(bgra, imgW, leftX, y, bgRs, bgGs, bgBs);
            AddPixel(bgra, imgW, rightX, y, bgRs, bgGs, bgBs);
        }

        byte bgR = 32, bgG = 35, bgB = 44;
        if (bgRs.Count > 0)
        {
            bgRs.Sort();
            bgGs.Sort();
            bgBs.Sort();
            int mid = bgRs.Count / 2;
            bgR = bgRs[mid];
            bgG = bgGs[mid];
            bgB = bgBs[mid];
        }

        // 在框内采样与背景色差异最大的亮色文字像素，尽量保留原文字颜色（如绿色 ATK、橙色 SPDEF、黄色名字）
        int bestR = 245, bestG = 248, bestB = 255;
        long sumR = 0, sumG = 0, sumB = 0;
        int fgCount = 0;

        int inStepX = Math.Max(1, (x1 - x0) / 20);
        int inStepY = Math.Max(1, (y1 - y0) / 10);
        int bgLum = (bgR * 299 + bgG * 587 + bgB * 114) / 1000;

        for (int y = y0; y < y1; y += inStepY)
        {
            int row = y * imgW * 4;
            for (int x = x0; x < x1; x += inStepX)
            {
                int idx = row + x * 4;
                byte b = bgra[idx];
                byte g = bgra[idx + 1];
                byte r = bgra[idx + 2];
                int maxc = Math.Max(r, Math.Max(g, b));
                int dist = Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB);
                if (maxc > 155 && dist > 110)
                {
                    sumR += r;
                    sumG += g;
                    sumB += b;
                    fgCount++;
                }
            }
        }

        if (fgCount >= 3)
        {
            bestR = (int)(sumR / fgCount);
            bestG = (int)(sumG / fgCount);
            bestB = (int)(sumB / fgCount);
        }

        // 确保文字与底色有足够对比度，否则自动保底清晰白字或深黑字
        int fgLum = (bestR * 299 + bestG * 587 + bestB * 114) / 1000;
        if (Math.Abs(fgLum - bgLum) < 85)
        {
            if (bgLum > 145)
            {
                bestR = 24; bestG = 28; bestB = 36;
            }
            else
            {
                bestR = 242; bestG = 246; bestB = 252;
            }
        }

        return (bgR, bgG, bgB, (byte)bestR, (byte)bestG, (byte)bestB);
    }

    private static void AddPixel(byte[] bgra, int imgW, int x, int y, List<byte> rs, List<byte> gs, List<byte> bs)
    {
        int idx = (y * imgW + x) * 4;
        bs.Add(bgra[idx]);
        gs.Add(bgra[idx + 1]);
        rs.Add(bgra[idx + 2]);
    }

    public void Dispose()
    {
        _rapidClient.Dispose();
    }
}
