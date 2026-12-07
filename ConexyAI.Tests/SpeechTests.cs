using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.Controller;
using ConexyAI.Service;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// LOCAL_STT: добавлено 2026-12-07 — контроллер /api/speech/recognize и локальный Whisper-провайдер:
// стабильные коды ответов (фронт кодирует против них), приоритет SpeechKit -> локальный STT и
// отсутствие распознанного текста в логах.
internal static class SpeechTests
{
    // Контракт фронта: 16 кГц моно 16-бит LPCM; 0,5 с = 16 000 байт. Чуть больше — валидный клип.
    private const int HalfSecondBytes = 16_000;
    private const int ValidAudioBytes = 32_000;

    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("speech: raw PCM is recognized by SpeechKit and returned as text", SpeechKitReturnsTextAsync);
        TestRegistry.Add("speech: an empty body is AUDIO_EMPTY and never reaches a provider", EmptyBodyAsync);
        TestRegistry.Add("speech: audio shorter than 0.5 s is AUDIO_TOO_SHORT", TooShortAudioAsync);
        TestRegistry.Add("speech: no recognizable speech is 422 NO_SPEECH", NoSpeechAsync);
        TestRegistry.Add("speech: a single-file multipart upload is accepted too", MultipartUploadAsync);
        TestRegistry.Add("speech: SpeechKit is preferred when configured; local STT when it is not", ProviderPriorityAsync);
        TestRegistry.Add("speech: no provider at all is 503 SPEECH_UNAVAILABLE", UnavailableAsync);
        TestRegistry.Add("speech: SpeechKit upstream failure is 502 SPEECH_UPSTREAM_FAILED", UpstreamFailureAsync);
        TestRegistry.Add("speech: a provider timeout is 504 SPEECH_TIMEOUT", TimeoutAsync);
        TestRegistry.Add("speech: recognized text never appears in the logs", NoSpeechInLogsAsync);
        TestRegistry.Add("speech: disabled local STT throws a clean unavailable exception", LocalDisabledAsync);
        TestRegistry.Add("speech: local STT rejects silence by RMS without loading a model", LocalSilenceGuardAsync);
        TestRegistry.Add("speech: a missing local model with no download URL is a clean unavailable exception", LocalMissingModelAsync);
    }

    // ---------------------------------------------------------------- controller contract

    private static async Task SpeechKitReturnsTextAsync()
    {
        var speechKit = new FakeSpeechKit
        {
            Handler = (_, _) => Task.FromResult(new SpeechRecognitionResult(true, Text: "поставь таймер на 10 минут"))
        };
        var controller = CreateController(speechKit, localSpeech: null, ConfiguredSpeechKit(), LoudAudio());

        var (status, error, text) = ReadResult(await controller.Recognize(CancellationToken.None));

        Assert(status == 200, $"recognized speech must be a 200, got {status}");
        Assert(text == "поставь таймер на 10 минут", $"the recognized text must be returned, got '{text}'");
        Assert(error is null, "a successful response carries no error code");
        Assert(speechKit.Calls == 1, "SpeechKit must have been called exactly once");
    }

    private static async Task EmptyBodyAsync()
    {
        var speechKit = new FakeSpeechKit();
        var controller = CreateController(speechKit, new FakeLocalSpeech(), ConfiguredSpeechKit(), Array.Empty<byte>());

        var (status, error, _) = ReadResult(await controller.Recognize(CancellationToken.None));

        Assert(status == 400 && error == "AUDIO_EMPTY", $"an empty body must be 400 AUDIO_EMPTY, got {status} {error}");
        Assert(speechKit.Calls == 0, "an empty body must not reach SpeechKit");
    }

    private static async Task TooShortAudioAsync()
    {
        var speechKit = new FakeSpeechKit();
        // Полсекунды минус один байт: короче минимального клипа, но не пустой.
        var controller = CreateController(speechKit, new FakeLocalSpeech(), ConfiguredSpeechKit(),
            new byte[HalfSecondBytes - 1]);

        var (status, error, _) = ReadResult(await controller.Recognize(CancellationToken.None));

        Assert(status == 400 && error == "AUDIO_TOO_SHORT",
            $"audio under 0.5 s must be 400 AUDIO_TOO_SHORT, got {status} {error}");
        Assert(speechKit.Calls == 0, "a too-short clip must not reach the provider");
    }

    private static async Task NoSpeechAsync()
    {
        var speechKit = new FakeSpeechKit
        {
            Handler = (_, _) => Task.FromResult(new SpeechRecognitionResult(false, Error: "No speech detected."))
        };
        var controller = CreateController(speechKit, localSpeech: null, ConfiguredSpeechKit(), LoudAudio());

        var (status, error, _) = ReadResult(await controller.Recognize(CancellationToken.None));

        Assert(status == 422 && error == "NO_SPEECH", $"no speech must be 422 NO_SPEECH, got {status} {error}");

        var local = new FakeLocalSpeech
        {
            Handler = (_, _) => Task.FromResult(new SpeechLocalResult(false, Error: "NO_SPEECH"))
        };
        var localController = CreateController(new FakeSpeechKit(), local, UnconfiguredSpeechKit(), LoudAudio());
        var (localStatus, localError, _) = ReadResult(await localController.Recognize(CancellationToken.None));
        Assert(localStatus == 422 && localError == "NO_SPEECH",
            $"local no-speech must be 422 NO_SPEECH, got {localStatus} {localError}");
    }

    private static async Task MultipartUploadAsync()
    {
        var speechKit = new FakeSpeechKit
        {
            Handler = (_, _) => Task.FromResult(new SpeechRecognitionResult(true, Text: "включи музыку"))
        };
        var body = MultipartBody(LoudAudio(), out var contentType);
        var controller = CreateController(speechKit, localSpeech: null, ConfiguredSpeechKit(), body, contentType);

        var (status, error, text) = ReadResult(await controller.Recognize(CancellationToken.None));

        Assert(status == 200 && error is null, $"a multipart upload must be recognized, got {status} {error}");
        Assert(text == "включи музыку", $"multipart text must be returned, got '{text}'");
        Assert(speechKit.Calls == 1, "the multipart file must reach SpeechKit");

        // Multipart без файла — тот же AUDIO_EMPTY, а не 500 из парсера формы.
        var emptyForm = MultipartBody(Array.Empty<byte>(), out var emptyContentType);
        var emptyController = CreateController(new FakeSpeechKit(), new FakeLocalSpeech(), ConfiguredSpeechKit(),
            emptyForm, emptyContentType);
        var (emptyStatus, emptyError, _) = ReadResult(await emptyController.Recognize(CancellationToken.None));
        Assert(emptyStatus == 400 && emptyError == "AUDIO_EMPTY",
            $"an empty multipart upload must be 400 AUDIO_EMPTY, got {emptyStatus} {emptyError}");
    }

    private static async Task ProviderPriorityAsync()
    {
        // Оба ключа SpeechKit заданы -> SpeechKit, локальный провайдер не трогаем.
        var speechKit = new FakeSpeechKit
        {
            Handler = (_, _) => Task.FromResult(new SpeechRecognitionResult(true, Text: "облако"))
        };
        var local = new FakeLocalSpeech
        {
            Handler = (_, _) => throw new InvalidOperationException("local STT must not be used when SpeechKit is configured")
        };
        var configured = CreateController(speechKit, local, ConfiguredSpeechKit(), LoudAudio());
        var (status, _, text) = ReadResult(await configured.Recognize(CancellationToken.None));
        Assert(status == 200 && text == "облако", $"SpeechKit must be preferred, got {status} '{text}'");
        Assert(speechKit.Calls == 1 && local.Calls == 0, "only SpeechKit runs when it is configured");

        // Ключей нет (прод): SpeechKit не вызывается, работает локальный Whisper.
        var unusedSpeechKit = new FakeSpeechKit
        {
            Handler = (_, _) => throw new InvalidOperationException("SpeechKit must not be called when not configured")
        };
        var usedLocal = new FakeLocalSpeech
        {
            Handler = (_, _) => Task.FromResult(new SpeechLocalResult(true, Text: "локально"))
        };
        var unconfigured = CreateController(unusedSpeechKit, usedLocal, UnconfiguredSpeechKit(), LoudAudio());
        var (localStatus, _, localText) = ReadResult(await unconfigured.Recognize(CancellationToken.None));
        Assert(localStatus == 200 && localText == "локально", $"local STT must be used without SpeechKit, got {localStatus} '{localText}'");
        Assert(unusedSpeechKit.Calls == 0 && usedLocal.Calls == 1, "only local STT runs when SpeechKit is not configured");
    }

    private static async Task UnavailableAsync()
    {
        // SpeechKit не настроен и локального провайдера нет вовсе.
        var noProvider = CreateController(new FakeSpeechKit(), localSpeech: null, UnconfiguredSpeechKit(), LoudAudio());
        var (status, error, _) = ReadResult(await noProvider.Recognize(CancellationToken.None));
        Assert(status == 503 && error == "SPEECH_UNAVAILABLE",
            $"no STT provider must be 503 SPEECH_UNAVAILABLE, got {status} {error}");

        // Локальный провайдер есть, но модель недоступна -> тот же код, а не 500.
        var broken = new FakeLocalSpeech { Handler = (_, _) => throw new LocalSpeechUnavailableException("model missing") };
        var unavailable = CreateController(new FakeSpeechKit(), broken, UnconfiguredSpeechKit(), LoudAudio());
        var (brokenStatus, brokenError, _) = ReadResult(await unavailable.Recognize(CancellationToken.None));
        Assert(brokenStatus == 503 && brokenError == "SPEECH_UNAVAILABLE",
            $"an unavailable local model must be 503 SPEECH_UNAVAILABLE, got {brokenStatus} {brokenError}");
    }

    private static async Task UpstreamFailureAsync()
    {
        var speechKit = new FakeSpeechKit { Handler = (_, _) => throw new HttpRequestException("upstream is down (secret detail)") };
        var controller = CreateController(speechKit, localSpeech: null, ConfiguredSpeechKit(), LoudAudio());

        var (status, error, _) = ReadResult(await controller.Recognize(CancellationToken.None));

        Assert(status == 502 && error == "SPEECH_UPSTREAM_FAILED",
            $"a SpeechKit failure must be 502 SPEECH_UPSTREAM_FAILED, got {status} {error}");
    }

    private static async Task TimeoutAsync()
    {
        // HttpClient.Timeout surfaces as TaskCanceledException/OperationCanceledException while the
        // client itself did not cancel; the response must be 504, not 500.
        var speechKit = new FakeSpeechKit { Handler = (_, _) => throw new TaskCanceledException("upstream timeout") };
        var controller = CreateController(speechKit, localSpeech: null, ConfiguredSpeechKit(), LoudAudio());
        var (status, error, _) = ReadResult(await controller.Recognize(CancellationToken.None));
        Assert(status == 504 && error == "SPEECH_TIMEOUT",
            $"a SpeechKit timeout must be 504 SPEECH_TIMEOUT, got {status} {error}");

        var local = new FakeLocalSpeech { Handler = (_, _) => throw new OperationCanceledException("local timeout") };
        var localController = CreateController(new FakeSpeechKit(), local, UnconfiguredSpeechKit(), LoudAudio());
        var (localStatus, localError, _) = ReadResult(await localController.Recognize(CancellationToken.None));
        Assert(localStatus == 504 && localError == "SPEECH_TIMEOUT",
            $"a local timeout must be 504 SPEECH_TIMEOUT, got {localStatus} {localError}");
    }

    private static async Task NoSpeechInLogsAsync()
    {
        const string secretSpeech = "мой пароль от банка hunter2";
        var logger = new ListLogger<SpeechController>();
        var speechKit = new FakeSpeechKit
        {
            Handler = (_, _) => Task.FromResult(new SpeechRecognitionResult(true, Text: secretSpeech))
        };
        var controller = CreateController(speechKit, localSpeech: null, ConfiguredSpeechKit(), LoudAudio(), logger: logger);

        var (status, _, text) = ReadResult(await controller.Recognize(CancellationToken.None));

        Assert(status == 200 && text == secretSpeech, "recognition itself must still work");
        Assert(logger.Messages.Count > 0, "the request must leave a status log line");
        Assert(logger.Messages.All(m => !m.Contains(secretSpeech)), "recognized speech must never be logged");
    }

    // ---------------------------------------------------------------- local service

    private static async Task LocalDisabledAsync()
    {
        using var service = NewLocalService(new LocalSpeechOptions { Enabled = false });
        var threw = false;
        try
        {
            await service.RecognizeAsync(LoudAudio());
        }
        catch (LocalSpeechUnavailableException)
        {
            threw = true;
        }

        Assert(threw, "a disabled local provider must throw LocalSpeechUnavailableException");
    }

    private static async Task LocalSilenceGuardAsync()
    {
        // Модели нет и скачать её неоткуда (ModelUrl пуст). Тихий клип не должен ни грузить модель,
        // ни падать: RMS-гард отвечает «речи нет» до инициализации Whisper.
        using var service = NewLocalService(new LocalSpeechOptions
        {
            Enabled = true,
            ModelPath = Path.Combine(Path.GetTempPath(), "conexy-no-model-" + Guid.NewGuid().ToString("N") + ".bin"),
            ModelUrl = string.Empty
        });

        var silent = await service.RecognizeAsync(new byte[ValidAudioBytes]);

        Assert(!silent.Success && silent.Text is null, "silence must be returned as a no-speech result");
        Assert(silent.Error == "NO_SPEECH", $"silence must carry the NO_SPEECH error, got '{silent.Error}'");
    }

    private static async Task LocalMissingModelAsync()
    {
        var missing = Path.Combine(Path.GetTempPath(), "conexy-no-model-" + Guid.NewGuid().ToString("N") + ".bin");
        using var service = NewLocalService(new LocalSpeechOptions
        {
            Enabled = true,
            ModelPath = missing,
            ModelUrl = string.Empty
        });

        var threw = false;
        try
        {
            // Не тихий клип: RMS-гард пропускает его, и сервис обязан сказать, что STT недоступен.
            await service.RecognizeAsync(LoudAudio());
        }
        catch (LocalSpeechUnavailableException)
        {
            threw = true;
        }

        Assert(threw, "a missing model with no download URL must throw LocalSpeechUnavailableException");
        Assert(!File.Exists(missing), "a failed local-STT request must not create a bogus model file");
    }

    // ---------------------------------------------------------------- helpers

    private static LocalSpeechService NewLocalService(LocalSpeechOptions options) =>
        new(new HttpClient(),
            Options.Create(options),
            NullLogger<LocalSpeechService>.Instance);

    private static SpeechController CreateController(
        ISpeechKitService speechKit,
        ILocalSpeechService? localSpeech,
        SpeechKitOptions speechKitOptions,
        byte[]? body = null,
        string? contentType = "audio/x-pcm",
        ILogger<SpeechController>? logger = null)
    {
        var controller = new SpeechController(
            speechKit,
            logger ?? NullLogger<SpeechController>.Instance,
            Options.Create(speechKitOptions),
            localSpeech);

        var payload = body ?? Array.Empty<byte>();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.ContentType = contentType;
        httpContext.Request.ContentLength = payload.Length;
        httpContext.Request.Body = new MemoryStream(payload);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static SpeechKitOptions ConfiguredSpeechKit() => new() { ApiKey = "test-api-key", FolderId = "test-folder" };

    private static SpeechKitOptions UnconfiguredSpeechKit() => new();

    /// <summary>Не-тихий PCM: чередующиеся ненулевые отсчёты, чтобы RMS-гард локального провайдера пропустил клип.</summary>
    private static byte[] LoudAudio()
    {
        var audio = new byte[ValidAudioBytes];
        for (var i = 0; i < audio.Length; i += 2)
        {
            audio[i] = 0x00;
            audio[i + 1] = 0x10;
        }

        return audio;
    }

    private static byte[] MultipartBody(byte[] file, out string contentType)
    {
        const string boundary = "conexy-test-boundary";
        contentType = $"multipart/form-data; boundary={boundary}";

        using var stream = new MemoryStream();
        void Write(string value) => stream.Write(Encoding.UTF8.GetBytes(value));

        Write($"--{boundary}\r\n");
        Write("Content-Disposition: form-data; name=\"file\"; filename=\"audio.pcm\"\r\n");
        Write("Content-Type: audio/x-pcm\r\n\r\n");
        if (file.Length > 0)
            stream.Write(file);
        Write($"\r\n--{boundary}--\r\n");
        return stream.ToArray();
    }

    private static (int Status, string? Error, string? Text) ReadResult(IActionResult result)
    {
        var objectResult = result as ObjectResult
            ?? throw new InvalidOperationException($"Expected an ObjectResult, got {result.GetType().Name}.");
        var status = objectResult.StatusCode ?? 200;
        var json = JsonSerializer.SerializeToElement(objectResult.Value);
        string? Prop(string name) =>
            json.TryGetProperty(name, out var value) ? value.GetString() : null;
        return (status, Prop("error"), Prop("text"));
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private sealed class FakeSpeechKit : ISpeechKitService
    {
        public int Calls { get; private set; }

        public Func<byte[], CancellationToken, Task<SpeechRecognitionResult>> Handler { get; set; } =
            (_, _) => Task.FromResult(new SpeechRecognitionResult(false, Error: "not configured in the fake"));

        public Task<SpeechRecognitionResult> RecognizeAsync(byte[] audio, CancellationToken ct = default)
        {
            Calls++;
            return Handler(audio, ct);
        }

        public Task<byte[]> SynthesizeAsync(string text, CancellationToken ct = default) =>
            throw new NotSupportedException("TTS is not part of the STT controller tests.");
    }

    private sealed class FakeLocalSpeech : ILocalSpeechService
    {
        public int Calls { get; private set; }

        public Func<byte[], CancellationToken, Task<SpeechLocalResult>> Handler { get; set; } =
            (_, _) => Task.FromResult(new SpeechLocalResult(false, Error: "NO_SPEECH"));

        public Task<SpeechLocalResult> RecognizeAsync(byte[] pcm16le, CancellationToken ct = default)
        {
            Calls++;
            return Handler(pcm16le, ct);
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Messages)
                Messages.Add(formatter(state, exception));
        }
    }
}
