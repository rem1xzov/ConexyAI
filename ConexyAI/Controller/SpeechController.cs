using ConexyAI.Configuration;
using ConexyAI.Extensions;
using ConexyAI.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace ConexyAI.Controller;

/// <summary>
/// Live voice mode (only used for <c>ConexyV1-flash</c>): speech-to-text and text-to-speech.
/// STT runs through Yandex SpeechKit when it is configured, otherwise through the self-hosted
/// Whisper provider; TTS always uses Yandex SpeechKit.
/// </summary>
[ApiController]
[Route("api/speech")]
[Authorize]
public class SpeechController : ControllerBase
{
    /// <summary>
    /// Shortest accepted clip: 0.5 s of 16 kHz 16-bit mono LPCM. Anything shorter cannot contain a
    /// meaningful utterance, so both providers answer <c>AUDIO_TOO_SHORT</c> before any work is done.
    /// </summary>
    public const int MinAudioBytes = 16_000; // 0.5s * 16_000 Hz * 2 bytes

    private const int PcmSampleRate = 16_000;

    private readonly ISpeechKitService _speechKit;
    private readonly ILogger<SpeechController> _logger;
    private readonly IOptions<SpeechKitOptions>? _speechKitOptions;
    private readonly ILocalSpeechService? _localSpeech;

    /// <param name="speechKit">Yandex SpeechKit client; also backs TTS.</param>
    /// <param name="logger">Request logger; recognized text must never reach it.</param>
    /// <param name="speechKitOptions">
    /// Needed to decide whether SpeechKit is configured (both the API key and the folder id). Optional
    /// so tests and manual construction that only exercise TTS keep working.
    /// </param>
    /// <param name="localSpeech">Self-hosted Whisper fallback, used only when SpeechKit is not configured.</param>
    public SpeechController(
        ISpeechKitService speechKit,
        ILogger<SpeechController> logger,
        IOptions<SpeechKitOptions>? speechKitOptions = null,
        ILocalSpeechService? localSpeech = null)
    {
        _speechKit = speechKit;
        _logger = logger;
        _speechKitOptions = speechKitOptions;
        _localSpeech = localSpeech;
    }

    /// <summary>
    /// Recognizes speech from an uploaded audio clip. Accepts either a raw PCM body
    /// (Content-Type: audio/x-pcm) or a multipart upload with a single file. The client
    /// sends 16 kHz mono 16-bit LPCM (the format the frontend converts the mic into).
    /// </summary>
    /// <remarks>
    /// Response contract (stable codes, the web client codes against them):
    /// 200 <c>{ "text": ... }</c>; 400 <c>AUDIO_EMPTY</c> / <c>AUDIO_TOO_SHORT</c>;
    /// 422 <c>NO_SPEECH</c>; 503 <c>SPEECH_UNAVAILABLE</c>; 502 <c>SPEECH_UPSTREAM_FAILED</c>;
    /// 504 <c>SPEECH_TIMEOUT</c>.
    /// </remarks>
    [HttpPost("recognize")]
    [EnableRateLimiting(AuthRateLimitPolicies.Speech)]
    [RequestSizeLimit(2_000_000)] // ~2MB, comfortably above the 30s/16kHz/16-bit STT limit
    public async Task<IActionResult> Recognize(CancellationToken ct)
    {
        var audio = await ReadAudioAsync(ct);
        if (audio.Length == 0)
            return BadRequest(new { error = "AUDIO_EMPTY" });

        if (audio.Length < MinAudioBytes)
            return BadRequest(new { error = "AUDIO_TOO_SHORT" });

        // LOCAL_STT: приоритет провайдеров — SpeechKit, если заданы ОБА его ключа; иначе локальный
        // Whisper. Если доступен только SpeechKit, а он упал, локального фолбэка нет: клиент получает
        // честный 502, а не другой провайдер с другим качеством.
        return IsSpeechKitConfigured()
            ? await RecognizeWithSpeechKitAsync(audio, ct)
            : await RecognizeWithLocalAsync(audio, ct);
    }

    /// <summary>Reads the clip from a single-file multipart upload or from the raw request body.</summary>
    private async Task<byte[]> ReadAudioAsync(CancellationToken ct)
    {
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            if (form.Files.Count == 0)
                return Array.Empty<byte>();

            await using var upload = new MemoryStream();
            await form.Files[0].CopyToAsync(upload, ct);
            return upload.ToArray();
        }

        await using var body = new MemoryStream();
        await Request.Body.CopyToAsync(body, ct);
        return body.ToArray();
    }

    /// <summary>SpeechKit is usable only when both credentials are configured.</summary>
    private bool IsSpeechKitConfigured()
    {
        var options = _speechKitOptions?.Value;
        return options is not null
               && !string.IsNullOrWhiteSpace(options.ApiKey)
               && !string.IsNullOrWhiteSpace(options.FolderId);
    }

    private async Task<IActionResult> RecognizeWithSpeechKitAsync(byte[] audio, CancellationToken ct)
    {
        SpeechRecognitionResult result;
        try
        {
            result = await _speechKit.RecognizeAsync(audio, ct);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("SpeechKit STT not configured: {Error}", ex.Message);
            return SpeechUnavailable();
        }
        catch (HttpRequestException ex)
        {
            // PRIVACY_LOGS: в лог только метаданные, тело ответа апстрима может содержать речь.
            _logger.LogError(ex, "Yandex STT API failed (audio {AudioSeconds:F1}s, {AudioBytes} bytes).",
                AudioSeconds(audio), audio.Length);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "SPEECH_UPSTREAM_FAILED" });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient.Timeout fired (TaskCanceledException derives from OperationCanceledException).
            _logger.LogWarning("Yandex STT timed out (audio {AudioSeconds:F1}s).", AudioSeconds(audio));
            return SpeechTimeout();
        }

        return ToSpeechResult(result.Success, result.Text, audio);
    }

    private async Task<IActionResult> RecognizeWithLocalAsync(byte[] audio, CancellationToken ct)
    {
        if (_localSpeech is null)
        {
            _logger.LogWarning(
                "STT unavailable: SpeechKit is not configured and no local STT provider is registered.");
            return SpeechUnavailable();
        }

        try
        {
            var result = await _localSpeech.RecognizeAsync(audio, ct);
            return ToSpeechResult(result.Success, result.Text, audio);
        }
        catch (LocalSpeechUnavailableException ex)
        {
            _logger.LogWarning("Local STT unavailable: {Error}", ex.Message);
            return SpeechUnavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Local STT timed out (audio {AudioSeconds:F1}s).", AudioSeconds(audio));
            return SpeechTimeout();
        }
        catch (Exception ex)
        {
            // LOCAL_STT: сбой инференса (битая модель, нехватка памяти) — это ошибка провайдера, а не
            // клиента: отдаём стабильный код, чтобы фронт показал «сервис не ответил», а не 500 без тела.
            _logger.LogError(ex, "Local STT failed (audio {AudioSeconds:F1}s).", AudioSeconds(audio));
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "SPEECH_UPSTREAM_FAILED" });
        }
    }

    private IActionResult ToSpeechResult(bool success, string? text, byte[] audio)
    {
        // Пустой/пробельный текст — это «речи не распознано», а не успех: фронт не должен вставлять
        // пустую строку в поле ввода.
        if (!success || string.IsNullOrWhiteSpace(text))
        {
            _logger.LogInformation("STT returned no speech for {AudioSeconds:F1}s audio.", AudioSeconds(audio));
            return StatusCode(StatusCodes.Status422UnprocessableEntity, new { error = "NO_SPEECH" });
        }

        // PRIVACY_LOGS: в лог только метаданные; распознанный текст — это речь пользователя.
        _logger.LogInformation("STT recognized speech from {AudioSeconds:F1}s audio ({Chars} chars).",
            AudioSeconds(audio), text.Length);
        return Ok(new { text = text.Trim() });
    }

    private IActionResult SpeechUnavailable() =>
        StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "SPEECH_UNAVAILABLE" });

    private IActionResult SpeechTimeout() =>
        StatusCode(StatusCodes.Status504GatewayTimeout, new { error = "SPEECH_TIMEOUT" });

    private static double AudioSeconds(byte[] audio) => audio.Length / (double)(PcmSampleRate * 2);

    // SPEECH_HARDENING: добавлено 2026-09-24 (ревью L7) — было до 20 000 символов без лимита частоты,
    // и текст уезжал в URL запроса к Yandex. Теперь: текст только в теле POST (см. SpeechKitService),
    // не длиннее MaxTextLength, 10 запросов в минуту на пользователя (политика "speech").
    public const int MaxTextLength = 2000;

    /// <summary>
    /// Synthesizes speech from text (at most <see cref="MaxTextLength"/> characters) and returns a
    /// WAV file (16-bit PCM).
    /// </summary>
    [HttpPost("synthesize")]
    [EnableRateLimiting(AuthRateLimitPolicies.Speech)]
    [RequestSizeLimit(64_000)]
    public async Task<IActionResult> Synthesize([FromBody] SynthesizeRequest request, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Text))
            return BadRequest(new { error = "TEXT_REQUIRED" });

        if (request.Text.Length > MaxTextLength)
            return BadRequest(new { error = "TEXT_TOO_LONG", maxLength = MaxTextLength });

        // ERROR_REDACTION: 2026-09-24 (ревью L12) — клиенту только стабильные коды; подробности
        // (конфиг, ответ апстрима) остаются в логе.
        try
        {
            var wav = await _speechKit.SynthesizeAsync(request.Text, ct);
            return File(wav, "audio/wav");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("Speech synthesis unavailable: {Error}", ex.Message);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "SPEECH_UNAVAILABLE" });
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Speech synthesis upstream failure.");
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "SPEECH_UPSTREAM_FAILED" });
        }
    }
}

public record SynthesizeRequest(string Text);
