namespace ConexyAI.Configuration;

// LOCAL_STT: добавлено 2026-12-07 — self-hosted распознавание речи без ключей (Whisper.net, CPU).
// Живёт рядом с SpeechKit: если SpeechKit:ApiKey/FolderId не заданы (а в проде их нет), STT
// работает локально по этим настройкам. Модель — ggml-файл whisper.cpp; если её нет на диске,
// сервис скачает её один раз по ModelUrl и переиспользует.
/// <summary>
/// Binds the <c>LocalSpeech</c> section of appsettings.json: self-hosted Whisper STT fallback
/// for the live voice mode when Yandex SpeechKit is not configured.
/// </summary>
public sealed class LocalSpeechOptions
{
    public const string SectionName = "LocalSpeech";

    /// <summary>Whether the local (Whisper) STT provider may be used at all.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Path to the ggml model. A relative path is resolved against the process working directory
    /// (in the container that is <c>/app</c>, so the volume mount lands exactly here).
    /// </summary>
    public string ModelPath { get; set; } = "speech-models/ggml-base-q5_1.bin";

    /// <summary>
    /// Where to download the model from when <see cref="ModelPath"/> is missing. Empty disables the
    /// download: in production the model is pre-downloaded on the host and mounted read-only.
    /// </summary>
    public string ModelUrl { get; set; } = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base-q5_1.bin";

    /// <summary>CPU threads used by whisper.cpp for inference (one decoding thread is enough per request).</summary>
    public int Threads { get; set; } = 2;

    /// <summary>
    /// Upper bound of audio sent to Whisper, in seconds. Longer uploads are truncated: the model is
    /// quadratic-ish in audio length, and live voice utterances are short.
    /// </summary>
    public int MaxAudioSeconds { get; set; } = 60;

    /// <summary>
    /// RMS threshold below which the clip is treated as silence: Whisper hallucinates words on
    /// near-silent input, so silence must be rejected before inference. 0.006 ≈ -44 dBFS.
    /// </summary>
    public double MinRms { get; set; } = 0.006;

    /// <summary>Hard cap of one model download (a first-boot download of the base model takes minutes).</summary>
    public int DownloadTimeoutSeconds { get; set; } = 1800;
}
