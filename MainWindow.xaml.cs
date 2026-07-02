using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AkashAI;

public partial class MainWindow : Window
{
    private const int ChunkDurationSeconds = 2;
    private const string InitialAudioLevelText = "Audio Level: 0.00";
    private readonly object _chunkLock = new();
    private readonly SemaphoreSlim _pythonServiceLock = new(1, 1);
    private readonly SemaphoreSlim _transcriptionSemaphore = new(1, 1);
    private WasapiLoopbackCapture? _capture;
    private MemoryStream _chunkBuffer = new();
    private CancellationTokenSource? _transcriptionCancellationSource;
    private Process? _pythonServiceProcess;
    private StreamWriter? _pythonServiceInput;
    private StreamReader? _pythonServiceOutput;
    private bool _isStopping;
    private int _chunkByteThreshold;
    private string? _lastTranscriptionError;
    private string? _lastDetectedQuestion;
    private string? _scriptPath;
    private PythonCommand? _pythonCommand;

    public MainWindow()
    {
        InitializeComponent();
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_capture is not null)
        {
            return;
        }

        try
        {
            _capture = new WasapiLoopbackCapture();
            _capture.DataAvailable += Capture_DataAvailable;
            _capture.RecordingStopped += Capture_RecordingStopped;
            _chunkByteThreshold = Math.Max(_capture.WaveFormat.AverageBytesPerSecond * ChunkDurationSeconds, 1);
            CancelPendingTranscription();
            _transcriptionCancellationSource = new CancellationTokenSource();
            _isStopping = false;
            _lastTranscriptionError = null;
            _lastDetectedQuestion = null;
            ResetChunkBuffer();

            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            AudioLevelTextBlock.Text = InitialAudioLevelText;
            TranscriptTextBox.Clear();
            DetectedQuestionTextBlock.Text = "None";
            QuestionTypeTextBlock.Text = "Unknown";

            _capture.StartRecording();
            _ = Task.Run(() => WarmUpTranscriptionServiceAsync(_transcriptionCancellationSource.Token));
        }
        catch (Exception ex)
        {
            ReleaseCapture();
            CancelPendingTranscription();
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            MessageBox.Show(this, $"Unable to start audio capture.{Environment.NewLine}{ex.Message}", "Audio Capture Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        StopCapture();
    }

    private void Capture_DataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_capture is null)
        {
            return;
        }

        var audioLevel = CalculateAudioLevel(e.Buffer, e.BytesRecorded, _capture.WaveFormat);
        var chunkBytes = BufferChunkData(e.Buffer, e.BytesRecorded);

        Dispatcher.Invoke(() =>
        {
            AudioLevelTextBlock.Text = $"Audio Level: {audioLevel:0.00}";
        });

        if (chunkBytes is not null)
        {
            QueueChunkForTranscription(chunkBytes, _capture.WaveFormat);
        }
    }

    private void Capture_RecordingStopped(object? sender, StoppedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            ReleaseCapture();
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            AudioLevelTextBlock.Text = InitialAudioLevelText;

            if (!_isStopping && e.Exception is not null)
            {
                MessageBox.Show(this, $"Audio capture stopped unexpectedly.{Environment.NewLine}{e.Exception.Message}",
                    "Audio Capture Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        });
    }

    private byte[]? BufferChunkData(byte[] sourceBuffer, int bytesRecorded)
    {
        lock (_chunkLock)
        {
            _chunkBuffer.Write(sourceBuffer, 0, bytesRecorded);

            if (_chunkBuffer.Length < _chunkByteThreshold)
            {
                return null;
            }

            var chunkBytes = _chunkBuffer.ToArray();
            _chunkBuffer.SetLength(0);
            return chunkBytes;
        }
    }

    private void QueueChunkForTranscription(byte[] chunkBytes, WaveFormat waveFormat)
    {
        if (chunkBytes.Length == 0)
        {
            return;
        }

        var cancellationSource = _transcriptionCancellationSource;
        if (cancellationSource is null || cancellationSource.IsCancellationRequested)
        {
            return;
        }

        string tempFilePath;
        try
        {
            tempFilePath = WriteChunkToTempWav(chunkBytes, waveFormat);
        }
        catch (Exception ex)
        {
            ReportTranscriptionError($"Unable to save audio chunk: {ex.Message}");
            return;
        }

        _ = Task.Run(() => TranscribeChunkAsync(tempFilePath, cancellationSource.Token));
    }

    private async Task WarmUpTranscriptionServiceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await EnsureTranscriptionServiceAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportTranscriptionError(ex.Message);
        }
    }

    private async Task TranscribeChunkAsync(string wavPath, CancellationToken cancellationToken)
    {
        var lockTaken = false;

        try
        {
            await _transcriptionSemaphore.WaitAsync(cancellationToken);
            lockTaken = true;

            var transcript = await SendChunkToPythonServiceAsync(wavPath, cancellationToken);
            if (string.IsNullOrWhiteSpace(transcript))
            {
                return;
            }

            _lastTranscriptionError = null;
            HandleTranscriptSegment(transcript.Trim());
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportTranscriptionError(ex.Message);
        }
        finally
        {
            if (lockTaken)
            {
                _transcriptionSemaphore.Release();
            }

            TryDeleteFile(wavPath);
        }
    }

    private static string WriteChunkToTempWav(byte[] chunkBytes, WaveFormat waveFormat)
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), "AkashAI");
        Directory.CreateDirectory(tempDirectory);

        var tempFilePath = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}.wav");
        using var writer = new WaveFileWriter(tempFilePath, waveFormat);
        writer.Write(chunkBytes, 0, chunkBytes.Length);

        return tempFilePath;
    }

    private async Task<string> SendChunkToPythonServiceAsync(string wavPath, CancellationToken cancellationToken)
    {
        await EnsureTranscriptionServiceAsync(cancellationToken);

        if (_pythonServiceInput is null || _pythonServiceOutput is null)
        {
            throw new InvalidOperationException("Python transcription service is not available.");
        }

        var request = JsonSerializer.Serialize(new TranscriptionRequest(wavPath));
        await _pythonServiceInput.WriteLineAsync(request);
        await _pythonServiceInput.FlushAsync();

        var responseLineTask = _pythonServiceOutput.ReadLineAsync();
        var responseLine = await responseLineTask.WaitAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(responseLine))
        {
            throw new InvalidOperationException("Python transcription service returned an empty response.");
        }

        var response = JsonSerializer.Deserialize<TranscriptionResponse>(responseLine);
        if (response is null)
        {
            throw new InvalidOperationException("Python transcription service returned an invalid response.");
        }

        if (!string.IsNullOrWhiteSpace(response.error))
        {
            throw new InvalidOperationException(response.error);
        }

        return response.transcript ?? string.Empty;
    }

    private async Task EnsureTranscriptionServiceAsync(CancellationToken cancellationToken)
    {
        await _pythonServiceLock.WaitAsync(cancellationToken);

        try
        {
            if (_pythonServiceProcess is { HasExited: false } && _pythonServiceInput is not null && _pythonServiceOutput is not null)
            {
                return;
            }

            StopPythonService();

            _scriptPath ??= FindTranscriptionScriptPath() ?? throw new InvalidOperationException("Whisper script not found.");
            _pythonCommand ??= ResolvePythonCommand();

            var process = new Process();
            process.StartInfo.FileName = _pythonCommand.Executable;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.RedirectStandardInput = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;

            foreach (var prefixArgument in _pythonCommand.PrefixArguments)
            {
                process.StartInfo.ArgumentList.Add(prefixArgument);
            }

            process.StartInfo.ArgumentList.Add(_scriptPath);
            process.StartInfo.ArgumentList.Add("--service");

            try
            {
                process.ErrorDataReceived += PythonService_ErrorDataReceived;
                process.Start();
                process.BeginErrorReadLine();
            }
            catch (Win32Exception ex)
            {
                process.Dispose();
                throw new InvalidOperationException("Python was not found. Install Python 3 and faster-whisper, then try again.", ex);
            }

            var readyTask = process.StandardOutput.ReadLineAsync();
            var readyLine = await readyTask.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

            if (!string.Equals(readyLine, "READY", StringComparison.Ordinal))
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(true);
                    }
                }
                catch
                {
                }

                process.Dispose();
                throw new InvalidOperationException("Python transcription service failed to start.");
            }

            _pythonServiceProcess = process;
            _pythonServiceInput = process.StandardInput;
            _pythonServiceOutput = process.StandardOutput;
        }
        finally
        {
            _pythonServiceLock.Release();
        }
    }

    private void PythonService_ErrorDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data))
        {
            return;
        }

        Console.WriteLine($"[Whisper] {e.Data}");
    }

    private static PythonCommand ResolvePythonCommand()
    {
        var candidates = new[]
        {
            new PythonCommand("python"),
            new PythonCommand("py", "-3")
        };

        foreach (var candidate in candidates)
        {
            try
            {
                using var process = new Process();
                process.StartInfo.FileName = candidate.Executable;
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.CreateNoWindow = true;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;

                foreach (var prefixArgument in candidate.PrefixArguments)
                {
                    process.StartInfo.ArgumentList.Add(prefixArgument);
                }

                process.StartInfo.ArgumentList.Add("--version");
                process.Start();
                process.WaitForExit(3000);

                if (process.ExitCode == 0)
                {
                    return candidate;
                }
            }
            catch (Win32Exception)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        throw new InvalidOperationException("Python was not found. Install Python 3 and faster-whisper, then try again.");
    }

    private void AppendTranscript(string transcript)
    {
        Dispatcher.Invoke(() =>
        {
            if (!string.IsNullOrWhiteSpace(TranscriptTextBox.Text))
            {
                TranscriptTextBox.AppendText(Environment.NewLine);
            }

            TranscriptTextBox.AppendText(transcript);
            TranscriptTextBox.ScrollToEnd();
        });
    }

    private void HandleTranscriptSegment(string transcript)
    {
        AppendTranscript(transcript);

        var detection = QuestionDetector.Detect(transcript);
        if (detection is null)
        {
            return;
        }

        if (string.Equals(_lastDetectedQuestion, detection.QuestionText, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastDetectedQuestion = detection.QuestionText;

        Dispatcher.Invoke(() =>
        {
            DetectedQuestionTextBlock.Text = detection.QuestionText;
            QuestionTypeTextBlock.Text = detection.QuestionType;
        });
    }

    private void ReportTranscriptionError(string message)
    {
        if (string.Equals(_lastTranscriptionError, message, StringComparison.Ordinal))
        {
            return;
        }

        _lastTranscriptionError = message;
        AppendTranscript($"[Transcription error] {message}");
    }

    private string? FindTranscriptionScriptPath()
    {
        var candidateRoots = new[]
        {
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory
        };

        foreach (var startDirectory in candidateRoots)
        {
            var currentDirectory = startDirectory;

            for (var index = 0; index < 7 && !string.IsNullOrWhiteSpace(currentDirectory); index++)
            {
                var scriptPath = Path.Combine(currentDirectory, "Whisper", "transcribe_chunk.py");
                if (File.Exists(scriptPath))
                {
                    return scriptPath;
                }

                currentDirectory = Directory.GetParent(currentDirectory)?.FullName;
            }
        }

        return null;
    }

    private void StopCapture()
    {
        if (_capture is null)
        {
            return;
        }

        _isStopping = true;
        StopButton.IsEnabled = false;

        var pendingChunk = FlushBufferedChunk();
        if (pendingChunk is not null)
        {
            QueueChunkForTranscription(pendingChunk, _capture.WaveFormat);
        }

        _capture.StopRecording();
    }

    private byte[]? FlushBufferedChunk()
    {
        lock (_chunkLock)
        {
            if (_chunkBuffer.Length == 0)
            {
                return null;
            }

            var chunkBytes = _chunkBuffer.ToArray();
            _chunkBuffer.SetLength(0);
            return chunkBytes;
        }
    }

    private void ReleaseCapture()
    {
        if (_capture is null)
        {
            return;
        }

        _capture.DataAvailable -= Capture_DataAvailable;
        _capture.RecordingStopped -= Capture_RecordingStopped;
        _capture.Dispose();
        _capture = null;
        _isStopping = false;
    }

    private void CancelPendingTranscription()
    {
        _transcriptionCancellationSource?.Cancel();
        _transcriptionCancellationSource?.Dispose();
        _transcriptionCancellationSource = null;
    }

    private void ResetChunkBuffer()
    {
        lock (_chunkLock)
        {
            _chunkBuffer.Dispose();
            _chunkBuffer = new MemoryStream();
        }
    }

    private void StopPythonService()
    {
        try
        {
            if (_pythonServiceInput is not null)
            {
                _pythonServiceInput.WriteLine("{\"command\":\"shutdown\"}");
                _pythonServiceInput.Flush();
            }
        }
        catch
        {
        }

        try
        {
            if (_pythonServiceProcess is { HasExited: false })
            {
                _pythonServiceProcess.Kill(true);
            }
        }
        catch
        {
        }

        _pythonServiceInput?.Dispose();
        _pythonServiceOutput?.Dispose();
        _pythonServiceProcess?.Dispose();
        _pythonServiceInput = null;
        _pythonServiceOutput = null;
        _pythonServiceProcess = null;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static float CalculateAudioLevel(byte[] buffer, int bytesRecorded, WaveFormat waveFormat)
    {
        if (bytesRecorded == 0)
        {
            return 0f;
        }

        if (waveFormat.Encoding == WaveFormatEncoding.IeeeFloat && waveFormat.BitsPerSample == 32)
        {
            var max = 0f;

            for (var index = 0; index < bytesRecorded; index += 4)
            {
                var sample = Math.Abs(BitConverter.ToSingle(buffer, index));
                if (sample > max)
                {
                    max = sample;
                }
            }

            return Math.Min(max, 1f);
        }

        if (waveFormat.BitsPerSample == 16)
        {
            var max = 0f;

            for (var index = 0; index < bytesRecorded; index += 2)
            {
                var sample = Math.Abs(BitConverter.ToInt16(buffer, index) / 32768f);
                if (sample > max)
                {
                    max = sample;
                }
            }

            return Math.Min(max, 1f);
        }

        return 0f;
    }

    protected override void OnClosed(EventArgs e)
    {
        StopCapture();
        CancelPendingTranscription();
        StopPythonService();
        ReleaseCapture();
        ResetChunkBuffer();
        _pythonServiceLock.Dispose();
        _transcriptionSemaphore.Dispose();
        base.OnClosed(e);
    }

    private sealed record PythonCommand(string Executable, params string[] PrefixArguments);
    private sealed record TranscriptionRequest(string wav_path, string? command = null);
    private sealed record TranscriptionResponse(string? transcript, string? error);
}
