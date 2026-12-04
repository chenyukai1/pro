using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PROChineseOverlay.Core;

public sealed record RapidOcrBox(double X, double Y, double W, double H, string Text, double Score);

/// <summary>
/// 管理常驻后台 Python RapidOCR (PP-OCRv4) 子进程：
/// 模型仅启动时加载一次，后续通过二进制管道高速收发帧数据，关闭程序时自动清理。
/// </summary>
public sealed class RapidOcrClient : IDisposable
{
    private sealed class WorkerResponse
    {
        public bool Ready { get; set; }
        public string? Engine { get; set; }
        public List<WorkerItem>? Items { get; set; }
        [JsonPropertyName("has_more")]
        public bool HasMore { get; set; }
        public string? Error { get; set; }
    }

    private sealed class WorkerItem
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double H { get; set; }
        public string Text { get; set; } = string.Empty;
        public double Score { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private Process? _process;
    private BinaryWriter? _stdinWriter;
    private StreamReader? _stdoutReader;
    private bool _disposed;

    public bool IsReady { get; private set; }
    public string StatusMessage { get; private set; } = "未初始化";

    public async Task<bool> EnsureStartedAsync()
    {
        if (IsReady && _process != null && !_process.HasExited)
            return true;

        await _ioLock.WaitAsync();
        try
        {
            if (IsReady && _process != null && !_process.HasExited)
                return true;

            CleanupProcess();

            // 优先查找打包好的独立 rapidocr_worker.exe（绿色免 Python 版），找不到再回退到开发态 python 脚本
            var exeInDir = Path.Combine(AppContext.BaseDirectory, "OcrWorker", "rapidocr_worker", "rapidocr_worker.exe");
            var exeDirect = Path.Combine(AppContext.BaseDirectory, "OcrWorker", "rapidocr_worker.exe");
            var scriptPath = Path.Combine(AppContext.BaseDirectory, "OcrWorker", "rapidocr_worker.py");

            ProcessStartInfo psi;
            if (File.Exists(exeInDir))
            {
                psi = new ProcessStartInfo
                {
                    FileName = exeInDir,
                    WorkingDirectory = Path.GetDirectoryName(exeInDir)!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
            }
            else if (File.Exists(exeDirect))
            {
                psi = new ProcessStartInfo
                {
                    FileName = exeDirect,
                    WorkingDirectory = Path.GetDirectoryName(exeDirect)!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
            }
            else if (File.Exists(scriptPath))
            {
                psi = new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = $"-u \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
            }
            else
            {
                StatusMessage = "缺少 RapidOCR 运行组件";
                return false;
            }
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            var proc = Process.Start(psi);
            if (proc == null)
            {
                StatusMessage = "无法启动 Python RapidOCR 进程";
                return false;
            }

            _process = proc;
            _stdinWriter = new BinaryWriter(proc.StandardInput.BaseStream, Encoding.UTF8, leaveOpen: true);
            _stdoutReader = proc.StandardOutput;

            // 读取第一行就绪信号（等待模型加载完成）
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var readyLine = await _stdoutReader.ReadLineAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(readyLine))
            {
                var err = await proc.StandardError.ReadToEndAsync();
                StatusMessage = string.IsNullOrWhiteSpace(err) ? "RapidOCR 启动无响应" : err.Trim();
                CleanupProcess();
                return false;
            }

            var resp = JsonSerializer.Deserialize<WorkerResponse>(readyLine, JsonOptions);
            if (resp?.Ready == true)
            {
                IsReady = true;
                StatusMessage = resp.Engine ?? "RapidOCR PP-OCRv4";
                return true;
            }

            StatusMessage = "RapidOCR 握手失败";
            CleanupProcess();
            return false;
        }
        catch (Exception ex)
        {
            StatusMessage = $"RapidOCR 启动失败: {ex.Message}";
            CleanupProcess();
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<(IReadOnlyList<RapidOcrBox> Boxes, bool HasMore)> RecognizeBgraAsync(byte[] bgra, int width, int height)
    {
        if (!await EnsureStartedAsync())
            return (Array.Empty<RapidOcrBox>(), false);

        await _ioLock.WaitAsync();
        try
        {
            if (_process == null || _process.HasExited || _stdinWriter == null || _stdoutReader == null)
            {
                IsReady = false;
                return (Array.Empty<RapidOcrBox>(), false);
            }

            _stdinWriter.Write(width);
            _stdinWriter.Write(height);
            _stdinWriter.Write(bgra, 0, width * height * 4);
            _stdinWriter.Flush();

            var line = await _stdoutReader.ReadLineAsync();
            if (string.IsNullOrWhiteSpace(line))
            {
                IsReady = false;
                return (Array.Empty<RapidOcrBox>(), false);
            }

            var resp = JsonSerializer.Deserialize<WorkerResponse>(line, JsonOptions);
            if (resp?.Items == null || resp.Items.Count == 0)
                return (Array.Empty<RapidOcrBox>(), resp?.HasMore == true);

            var list = new List<RapidOcrBox>(resp.Items.Count);
            foreach (var it in resp.Items)
            {
                list.Add(new RapidOcrBox(it.X, it.Y, it.W, it.H, it.Text, it.Score));
            }
            return (list, resp.HasMore);
        }
        catch
        {
            IsReady = false;
            return (Array.Empty<RapidOcrBox>(), false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private void CleanupProcess()
    {
        IsReady = false;
        try { _stdinWriter?.Dispose(); } catch { }
        _stdinWriter = null;
        _stdoutReader = null;

        if (_process != null)
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
            try { _process.Dispose(); } catch { }
            _process = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CleanupProcess();
        _ioLock.Dispose();
    }
}
