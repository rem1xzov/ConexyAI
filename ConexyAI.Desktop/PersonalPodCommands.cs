using System.Net.Http.Json;
using System.Text.Json;

namespace ConexyAI.Desktop;

public sealed partial class ServerClient
{
    private const string PersonalHelp = """
        /pods new [Имя] · /pods call ID · /pods say ID текст · /pods task ID текст · /pods history ID
        /pods first ID номер-задания · /pods temp ID текст · /pods end ID · /pods stop ID номер-задания
        /pods mic ID секунды (Windows, 1–40 с) · запись и отправка
        /attach путь, затем /pods file ID запрос или /pods voice ID (WAV PCM16 моно 16 кГц)
        /pods export ID номер-задания docx|xlsx|pptx|md путь
        /pods download ID номер-задания путь · /pods memory ID [on|off|clear|set текст|export путь]
        /pods rules ID текст · /pods remind ID минуты текст · /pods summary ID минуты текст
        /pods schedules ID · /pods schedule ID номер pause|resume|now|delete
        /pods background ID pause|resume · /pods sources ID · /pods connect ID gmail|calendar|docs [ID-документа]
        /pods enable ID номер · /pods revoke ID номер · /pods read ID номер запрос
        """;
    private sealed record Notes(string Instructions, string Memory, bool MemoryOff);
    private sealed record Entry(Guid Id, Guid Request, string Kind, string State, string Prompt, string? Answer, string? FileName, string? Transcript);
    private sealed record ScheduleRow(Guid Id, DateTime Next, int Minutes, string Prompt, bool Paused);
    private sealed record SourceRow(Guid Id, string Account, string Source, string Resource);
    private sealed record Conversation(Notes Pod, Entry[] Messages, ScheduleRow[] Schedules, SourceRow[] Grants);
    private readonly Dictionary<Guid, Guid> _temporary = new();

    private static async Task<PendingAttachment?> RecordPodVoice(int seconds, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Ui.Error("Для голосового сообщения прикрепите WAV через /attach."); return null; }
        try
        {
            using var mic = new NAudio.Wave.WaveInEvent { WaveFormat = new NAudio.Wave.WaveFormat(16000, 16, 1) };
            using var pcm = new MemoryStream();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mic.DataAvailable += (_, e) => pcm.Write(e.Buffer, 0, e.BytesRecorded);
            mic.RecordingStopped += (_, e) => stopped.TrySetResult();
            Ui.Info($"Запись с микрофона · {seconds} с. Затем запись будет отправлена этому Pod.");
            mic.StartRecording();
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
            mic.StopRecording();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            using var wav = new MemoryStream();
            using (var w = new BinaryWriter(wav, System.Text.Encoding.UTF8, true))
            {
                w.Write("RIFF"u8); w.Write((int)pcm.Length + 36); w.Write("WAVEfmt "u8); w.Write(16);
                w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16);
                w.Write("data"u8); w.Write((int)pcm.Length); w.Write(pcm.ToArray());
            }
            return new PendingAttachment("voice.wav", "audio/wav", wav.ToArray(), false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { Ui.Error("Микрофон недоступен. Проверьте устройство записи."); return null; }
    }
    private async Task PersonalCommand(PodEntry pod, string[] args, CancellationToken ct)
    {
        var cmd = args[0].ToLowerInvariant();
        var url = "/" + pod.Id;
        var text = string.Join(" ", args.Skip(2));
        Guid? thread = null;
        if (cmd == "temp" || cmd == "end")
        {
            if (!_temporary.TryGetValue(pod.Id, out var session)) _temporary[pod.Id] = session = Guid.NewGuid();
            thread = session;
        }
        async Task<Conversation> Load()
        {
            using var r = await PodRequest(HttpMethod.Get, url + "/conversation" + (thread == null ? "" : "?thread=" + thread), null, ct);
            r.EnsureSuccessStatusCode();
            return (await r.Content.ReadFromJsonAsync<Conversation>(ct))!;
        }
        async Task Write(HttpMethod method, string suffix, object? body = null)
        {
            using var r = await PodRequest(method, url + suffix, body, ct);
            r.EnsureSuccessStatusCode();
            Ui.Info("Готово · /pods history " + args[1]);
        }
        static void Print(Entry m)
        {
            Ui.Info($"  {m.Id} · {m.Kind} · {m.State} · {SafeName(m.FileName ?? "")}");
            foreach (var line in (m.Prompt + "\n" + m.Transcript + "\n" + m.Answer).Split('\n'))
                if (line.Length > 0) Ui.Info("  " + SafeName(line));
        }
        var c = await Load();
        switch (cmd)
        {
            case "temp" when text.Length == 0:
            case "history":
                foreach (var m in c.Messages) Print(m);
                return;
            case "end":
                await Write(HttpMethod.Delete, "/temporary/" + thread);
                _temporary.Remove(pod.Id);
                return;
            case "rules":
                await Write(HttpMethod.Put, "/memory", c.Pod with { Instructions = text });
                return;
            case "memory":
                if (args.Length == 2) { Ui.Info(SafeName(c.Pod.Instructions) + "\n" + SafeName(c.Pod.Memory) + (c.Pod.MemoryOff ? " · off" : " · on")); return; }
                if (args[2] == "export" && args.Length > 3)
                {
                    await using var stream = new FileStream(string.Join(" ", args.Skip(3)), FileMode.CreateNew);
                    await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(c.Pod.Memory), ct);
                    return;
                }
                var notes = args[2] switch
                {
                    "on" or "off" => c.Pod with { MemoryOff = args[2] == "off" },
                    "clear" => c.Pod with { Memory = "" },
                    "set" when args.Length > 3 => c.Pod with { Memory = string.Join(" ", args.Skip(3)) },
                    _ => null
                };
                if (notes != null) { await Write(HttpMethod.Put, "/memory", notes); return; }
                break;
            case "first" when Guid.TryParse(text, out var first):
                await Write(HttpMethod.Post, "/messages/" + first + "/first");
                return;
            case "stop" when Guid.TryParse(text, out var work):
                await Write(HttpMethod.Delete, "/messages/" + work);
                return;
            case "export" when args.Length >= 5 && Guid.TryParse(args[2], out var outputId) && args[3] is "docx" or "xlsx" or "pptx" or "md":
                using (var output = await PodRequest(HttpMethod.Get, url + "/answers/" + outputId + "/" + args[3], null, ct))
                {
                    output.EnsureSuccessStatusCode();
                    await using var stream = new FileStream(string.Join(" ", args.Skip(4)), FileMode.CreateNew);
                    await output.Content.CopyToAsync(stream, ct);
                }
                return;
            case "download" when args.Length >= 4 && Guid.TryParse(args[2], out var fileId):
                using (var file = await PodRequest(HttpMethod.Get, url + "/files/" + fileId, null, ct))
                {
                    file.EnsureSuccessStatusCode();
                    await using var stream = new FileStream(string.Join(" ", args.Skip(3)), FileMode.CreateNew);
                    await file.Content.CopyToAsync(stream, ct);
                }
                return;
            case "background" when text is "pause" or "resume":
                await Write(HttpMethod.Put, "/background?paused=" + (text == "pause"));
                return;
            case "schedules":
                foreach (var s in c.Schedules) Ui.Info($"{s.Id} · {s.Next.ToLocalTime():g} · {s.Minutes} мин · {(s.Paused ? "Пауза" : "")} {SafeName(s.Prompt)}");
                return;
            case "schedule" when args.Length == 4 && Guid.TryParse(args[2], out var id) && args[3] is "pause" or "resume" or "now" or "delete":
                await Write(HttpMethod.Post, $"/schedules/{id}/{args[3]}");
                return;
            case "remind" or "summary" when args.Length >= 4 && int.TryParse(args[2], out var minutes) && minutes is > 0 and <= 525600:
                var source = cmd == "summary" && Guid.TryParse(args[3], out var src) ? src : (Guid?)null;
                await Write(HttpMethod.Put, "/schedules/" + Guid.NewGuid(), new
                {
                    prompt = string.Join(" ", args.Skip(source == null ? 3 : 4)),
                    next = DateTime.UtcNow.AddMinutes(minutes),
                    zone = TimeZoneInfo.Local.Id,
                    minutes = cmd == "summary" ? minutes : 0,
                    grantId = source
                });
                return;
            case "sources":
                foreach (var g in c.Grants) Ui.Info($"{g.Id} · {g.Source} · {SafeName(g.Account)} · {SafeName(g.Resource)}");
                Ui.Info("Доступ только для чтения. После входа проверьте аккаунт и выполните /pods enable ID номер.");
                return;
            case "connect" when args.Length >= 3 && args[2] is "gmail" or "calendar" or "docs":
                using (var login = await PodRequest(HttpMethod.Post, url + "/sources/" + args[2] + "?resource=" + Uri.EscapeDataString(args.ElementAtOrDefault(3) ?? ""), null, ct))
                {
                    login.EnsureSuccessStatusCode();
                    var link = (await login.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("url").GetString()!;
                    if (link.StartsWith("https://accounts.google.com/", StringComparison.Ordinal)) Ui.Info(link);
                }
                return;
            case "enable" or "revoke" when Guid.TryParse(text, out var grant):
                await Write(cmd == "enable" ? HttpMethod.Put : HttpMethod.Delete, "/grants/" + grant);
                return;
            case "mic" or "file" or "voice" or "task" or "say" or "temp" or "read":
                object? attachment = null;
                string? transcript = null;
                Guid? grantId = null;
                if (cmd == "read")
                {
                    if (args.Length < 4 || !Guid.TryParse(args[2], out var selected)) break;
                    grantId = selected;
                    text = string.Join(" ", args.Skip(3));
                }
                if (cmd is "mic" or "voice" or "file")
                {
                    PendingAttachment? f;
                    if (cmd == "mic")
                    {
                        if (!int.TryParse(text, out var seconds) || seconds is < 1 or > 40) break;
                        f = await RecordPodVoice(seconds, ct);
                        if (f == null) return;
                        text = "";
                    }
                    else if (Attachments.Pending.Count != 1 || Attachments.Pending[0].Bytes.Length > 5242880)
                    { Ui.Error("Сначала /attach одного файла до 5 МБ."); return; }
                    else f = Attachments.Pending[0];
                    attachment = new { f.FileName, f.ContentType, contentBase64 = Convert.ToBase64String(f.Bytes) };
                    if (cmd is "voice" or "mic")
                    {
                        if (f.Bytes.Length < 44 || BitConverter.ToInt32(f.Bytes, 24) != 16000 || BitConverter.ToInt16(f.Bytes, 22) != 1 ||
                            BitConverter.ToInt16(f.Bytes, 34) != 16 || !f.Bytes.AsSpan(36, 4).SequenceEqual("data"u8))
                        { Ui.Error("Нужен WAV PCM16, моно 16 кГц со стандартным заголовком."); return; }
                        using var speech = new HttpRequestMessage(HttpMethod.Post, "api/speech/recognize")
                        { Content = new ByteArrayContent(f.Bytes, 44, f.Bytes.Length - 44) };
                        speech.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
                        speech.Content.Headers.ContentType = new("audio/x-pcm");
                        using var result = await _http.SendAsync(speech, ct);
                        result.EnsureSuccessStatusCode();
                        transcript = (await result.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("text").GetString();
                    }
                }
                var request = Guid.NewGuid();
                await Write(HttpMethod.Post, "/messages", new { request, prompt = text, kind = cmd == "task" ? "task" : "chat", thread, grantId, file = attachment, transcript });
                if (attachment != null && cmd != "mic") Attachments.Clear();
                if (cmd == "task") return;
                for (int i = 0; i < 18; i++)
                {
                    await Task.Delay(1000, ct);
                    var entry = (await Load()).Messages.FirstOrDefault(m => m.Request == request);
                    if (entry != null && entry.State is not ("queued" or "running")) { Print(entry); return; }
                }
                Ui.Info("Ответ ещё готовится.");
                return;
        }
        Ui.Info(PersonalHelp);
    }
}
