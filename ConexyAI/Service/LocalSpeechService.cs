using System.Diagnostics;
using System.Text;
using ConexyAI.Configuration;
using Microsoft.Extensions.Options;
using Whisper.net;

namespace ConexyAI.Service;

// LOCAL_STT: добавлено 2026-12-07 — self-hosted распознавание речи на Whisper.net (CPU, whisper.cpp).
// Зачем: Web Speech API в браузерах ходит в Google/Microsoft, часто недоступен, а ключей Yandex
// SpeechKit в проде нет. Модель ggml лежит в томе и читается процессом, ключи не нужны.
// Модель грузится лениво при первом запросе (не на старте приложения: без модели сервер должен
// подниматься и работать), один раз на процесс; дальше на каждый запрос создаётся дешёвый процессор.
/// <summary>
/// Local (self-hosted) STT backed by Whisper.net on CPU. The model is loaded lazily and once per
/// process; each request builds a short-lived processor on top of the shared factory.
/// </summary>
public sealed class LocalSpeechService : ILocalSpeechService, IDisposable
{
    /// <summary>Name of the dedicated <see cref="IHttpClientFactory"/> client used for the model download.</summary>
    public const string HttpClientName = "local-speech";

    // The web client converts the mic to 16 kHz mono 16-bit LPCM before uploading.
    private const int SampleRate = 16_000;
    private const int BytesPerSample = 2;

    private readonly HttpClient _httpClient;
    private readonly LocalSpeechOptions _options;
    private readonly ILogger<LocalSpeechService> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private volatile WhisperFactory? _factory;

    public LocalSpeechService(
        HttpClient httpClient,
        IOptions<LocalSpeechOptions> options,
        ILogger<LocalSpeechService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<SpeechLocalResult> RecognizeAsync(byte[] pcm16le, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            throw new LocalSpeechUnavailableException(
                "Local STT is disabled (LocalSpeech:Enabled=false).");

        if (pcm16le is null || pcm16le.Length == 0)
            return NoSpeech();

        var samples = ToSamples(pcm16le, out var rms);

        // LOCAL_STT: Whisper галлюцинирует слова на тишине/шуме, поэтому тишину отсекаем до
        // инференса. Заодно это единственный дешёвый способ ответить 422 без загрузки модели.
        if (samples.Length == 0 || rms < _options.MinRms)
        {
            _logger.LogInformation(
                "Local STT skipped silence: {AudioSeconds:F1}s audio, RMS {Rms:F4} below {MinRms:F4}.",
                samples.Length / (double)SampleRate, rms, _options.MinRms);
            return NoSpeech();
        }

        var factory = await GetFactoryAsync(ct);

        using var processor = factory.CreateBuilder()
            .WithLanguage("ru")
            .WithThreads(Math.Max(1, _options.Threads))
            .Build();

        var stopwatch = Stopwatch.StartNew();
        var text = new StringBuilder();
        await foreach (var segment in processor.ProcessAsync(samples, ct))
            text.Append(segment.Text);
        stopwatch.Stop();

        var recognized = text.ToString().Trim();
        // PRIVACY_LOGS: распознанный текст — это речь пользователя; в лог идут только секунды,
        // время и длина, никогда сам текст.
        _logger.LogInformation(
            "Local STT transcribed {AudioSeconds:F1}s audio in {ElapsedMs} ms ({Chars} chars).",
            samples.Length / (double)SampleRate, stopwatch.ElapsedMilliseconds, recognized.Length);

        return string.IsNullOrWhiteSpace(recognized)
            ? NoSpeech()
            : new SpeechLocalResult(true, Text: recognized);
    }

    /// <summary>PCM16-LE bytes -> float samples in [-1, 1], truncated to <see cref="LocalSpeechOptions.MaxAudioSeconds"/>.</summary>
    private float[] ToSamples(byte[] pcm16le, out double rms)
    {
        var sampleCount = pcm16le.Length / BytesPerSample;
        var maxSamples = _options.MaxAudioSeconds > 0
            ? _options.MaxAudioSeconds * SampleRate
            : sampleCount;
        if (sampleCount > maxSamples)
            sampleCount = maxSamples;

        var samples = new float[sampleCount];
        double sumSquares = 0;
        for (var i = 0; i < sampleCount; i++)
        {
            var sample = (short)(pcm16le[i * BytesPerSample] | (pcm16le[i * BytesPerSample + 1] << 8));
            var normalized = sample / 32768f;
            samples[i] = normalized;
            sumSquares += (double)normalized * normalized;
        }

        rms = sampleCount == 0 ? 0 : Math.Sqrt(sumSquares / sampleCount);
        return samples;
    }

    private async Task<WhisperFactory> GetFactoryAsync(CancellationToken ct)
    {
        var loaded = _factory;
        if (loaded is not null)
            return loaded;

        await _initLock.WaitAsync(ct);
        try
        {
            loaded = _factory;
            if (loaded is not null)
                return loaded;

            var modelPath = await EnsureModelAsync(ct);

            var stopwatch = Stopwatch.StartNew();
            try
            {
                _factory = WhisperFactory.FromPath(modelPath);
            }
            catch (Exception ex)
            {
                throw new LocalSpeechUnavailableException(
                    $"Local STT model at '{modelPath}' could not be loaded: {ex.Message}", ex);
            }

            stopwatch.Stop();
            // LOG_METADATA: только путь/размер/время загрузки, без содержимого аудио.
            _logger.LogInformation(
                "Local STT model loaded from {ModelPath} in {ElapsedMs} ms ({ModelMb:F0} MB).",
                modelPath, stopwatch.ElapsedMilliseconds, new FileInfo(modelPath).Length / 1024d / 1024d);
            return _factory!;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// Returns the path of a usable model file, downloading it from <see cref="LocalSpeechOptions.ModelUrl"/>
    /// on first use. The download goes to a temp file and is atomically moved into place, so a crash
    /// mid-download never leaves a half-written model that later fails to load.
    /// </summary>
    private async Task<string> EnsureModelAsync(CancellationToken ct)
    {
        var modelPath = ResolveModelPath();
        if (File.Exists(modelPath) && new FileInfo(modelPath).Length > 0)
            return modelPath;

        if (string.IsNullOrWhiteSpace(_options.ModelUrl))
            throw new LocalSpeechUnavailableException(
                $"Local STT model '{modelPath}' is missing and LocalSpeech:ModelUrl is empty.");

        var directory = Path.GetDirectoryName(modelPath);
        if (string.IsNullOrEmpty(directory))
            throw new LocalSpeechUnavailableException($"Local STT model path '{modelPath}' has no directory.");

        var tempPath = modelPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stopwatch = Stopwatch.StartNew();
        try
        {
            Directory.CreateDirectory(directory);
            _logger.LogInformation(
                "Local STT model missing at {ModelPath}; downloading from {ModelUrl} (timeout {TimeoutSeconds}s)...",
                modelPath, _options.ModelUrl, _options.DownloadTimeoutSeconds);

            // Download имеет свой предел времени, а не только общий HttpClient.Timeout: первая
            // загрузка base-модели на медленном канале занимает минуты.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.DownloadTimeoutSeconds)));

            using var response = await _httpClient.GetAsync(
                _options.ModelUrl, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
                throw new LocalSpeechUnavailableException(
                    $"Model download from '{_options.ModelUrl}' failed with HTTP {(int)response.StatusCode}.");

            await using (var source = await response.Content.ReadAsStreamAsync(timeoutCts.Token))
            await using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81_920, useAsync: true))
            {
                await source.CopyToAsync(target, timeoutCts.Token);
            }

            var downloadedBytes = new FileInfo(tempPath).Length;
            if (downloadedBytes == 0)
                throw new LocalSpeechUnavailableException(
                    $"Model download from '{_options.ModelUrl}' returned an empty file.");

            File.Move(tempPath, modelPath, overwrite: true);
            stopwatch.Stop();
            _logger.LogInformation(
                "Local STT model downloaded to {ModelPath} in {ElapsedMs} ms ({ModelMb:F0} MB).",
                modelPath, stopwatch.ElapsedMilliseconds, downloadedBytes / 1024d / 1024d);
            return modelPath;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDelete(tempPath);
            throw new LocalSpeechUnavailableException(
                $"Model download from '{_options.ModelUrl}' timed out after {_options.DownloadTimeoutSeconds}s.");
        }
        catch (OperationCanceledException)
        {
            // Запрос клиента отменён посреди загрузки — модель не скачана, следующий запрос попробует снова.
            TryDelete(tempPath);
            throw;
        }
        catch (LocalSpeechUnavailableException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            throw new LocalSpeechUnavailableException(
                $"Local STT model could not be downloaded to '{modelPath}': {ex.Message}", ex);
        }
    }

    private string ResolveModelPath()
    {
        var configured = string.IsNullOrWhiteSpace(_options.ModelPath)
            ? new LocalSpeechOptions().ModelPath
            : _options.ModelPath;
        // Относительный путь — от рабочего каталога процесса: в контейнере это /app, поэтому том
        // speech-models монтируется ровно туда, куда смотрит LocalSpeech:ModelPath по умолчанию.
        return Path.IsPathRooted(configured)
            ? configured
            : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), configured));
    }

    private static SpeechLocalResult NoSpeech() => new(false, Error: "NO_SPEECH");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Недоскачанная временная модель не мешает: при следующем запуске её перезапишут.
        }
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _factory = null;
        _initLock.Dispose();
    }
}
