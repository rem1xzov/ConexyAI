namespace ConexyAI.Service;

// LOCAL_STT: добавлено 2026-12-07 — локальный (self-hosted) STT вместо недоступного SpeechKit.
/// <summary>
/// Result of a local Whisper STT call. <see cref="Success"/> is false when the audio contained no
/// recognizable speech (silence, noise, empty transcript); configuration/runtime problems are
/// reported by throwing <see cref="LocalSpeechUnavailableException"/> instead.
/// </summary>
public sealed record SpeechLocalResult(bool Success, string? Text = null, string? Error = null);

/// <summary>
/// Raised when local STT cannot run at all: the provider is disabled, the model is missing and
/// cannot be downloaded, or the native whisper runtime failed to load. The caller maps this to a
/// "speech unavailable" response; the app must not crash because of it.
/// </summary>
public sealed class LocalSpeechUnavailableException : Exception
{
    public LocalSpeechUnavailableException(string message) : base(message)
    {
    }

    public LocalSpeechUnavailableException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// Self-hosted speech-to-text (Whisper.net on CPU) used when Yandex SpeechKit is not configured.
/// </summary>
public interface ILocalSpeechService
{
    /// <summary>
    /// Recognizes speech from raw <b>16 kHz mono 16-bit little-endian LPCM</b> bytes (the format the
    /// web client converts the microphone into). Returns a no-speech result for silent audio.
    /// </summary>
    /// <exception cref="LocalSpeechUnavailableException">The provider is disabled or the model/runtime is unavailable.</exception>
    Task<SpeechLocalResult> RecognizeAsync(byte[] pcm16le, CancellationToken ct = default);
}
