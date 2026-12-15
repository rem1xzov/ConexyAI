namespace ConexyAI.Service.Office;

// OFFICE_IMAGES: добавлено 2026-12-15 — картинки в .pptx/.docx из Markdown `![alt](путь или URL)`.
// Реальный прогон: агент не мог собрать презентацию с картинками из интернета и уходил в цикл
// python-скриптов, потому что create_document выбрасывал изображения в alt-текст. Теперь байты
// картинок доставляет резолвер вызывающего (рабочая папка, ПК пользователя или https), а писатели
// встраивают их в пакет. Формат и размеры читаются из сигнатуры — внешние зависимости не нужны.
internal sealed record OfficeImage(byte[] Bytes, string ContentType, int WidthPx, int HeightPx);

internal static class OfficeImages
{
    /// <summary>Предел на одну картинку: больше — не встраиваем, остаётся alt-текст.</summary>
    public const int MaxImageBytes = 8 * 1024 * 1024;

    /// <summary>Предел на количество картинок в одном документе.</summary>
    public const int MaxImages = 24;

    /// <summary>Цели всех inline-картинок документа, в порядке появления, без повторов.</summary>
    public static IReadOnlyList<string> CollectTargets(IReadOnlyList<MdBlock> blocks)
    {
        var targets = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Runs(IEnumerable<MdRun> runs)
        {
            foreach (var run in runs)
            {
                if (run.Image is { Length: > 0 } target && seen.Add(target))
                    targets.Add(target);
            }
        }

        void Blocks(IEnumerable<MdBlock> list)
        {
            foreach (var block in list)
            {
                switch (block)
                {
                    case MdHeading h: Runs(h.Runs); break;
                    case MdParagraph p: Runs(p.Runs); break;
                    case MdListItem li: Runs(li.Runs); break;
                    case MdQuote q: Blocks(q.Blocks); break;
                    case MdTable t:
                        foreach (var row in t.Cells)
                            foreach (var cell in row)
                                Runs(cell);
                        break;
                }
            }
        }

        Blocks(blocks);
        return targets;
    }

    /// <summary>Формат и размеры из сигнатуры файла; null — формат не поддерживается Office.</summary>
    public static OfficeImage? TryDecode(byte[] bytes)
    {
        if (bytes.Length is < 24 or > MaxImageBytes)
            return null;

        // PNG: 89 50 4E 47 … IHDR: ширина/высота big-endian на 16/20.
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            var width = Be32(bytes, 16);
            var height = Be32(bytes, 20);
            return width > 0 && height > 0 ? new OfficeImage(bytes, "image/png", width, height) : null;
        }

        // GIF: "GIF8", ширина/высота little-endian на 6/8.
        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
        {
            var width = bytes[6] | (bytes[7] << 8);
            var height = bytes[8] | (bytes[9] << 8);
            return width > 0 && height > 0 ? new OfficeImage(bytes, "image/gif", width, height) : null;
        }

        // BMP: "BM", ширина/высота little-endian на 18/22.
        if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            var width = BitConverter.ToInt32(bytes, 18);
            var height = Math.Abs(BitConverter.ToInt32(bytes, 22));
            return width > 0 && height > 0 ? new OfficeImage(bytes, "image/bmp", width, height) : null;
        }

        // JPEG: FF D8, маркеры SOF0..SOF15 (кроме DHT/JPG/DAC) несут размеры.
        if (bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var i = 2;
            while (i + 9 < bytes.Length)
            {
                if (bytes[i] != 0xFF) { i++; continue; }
                var marker = bytes[i + 1];
                if (marker is 0xD8 or 0x01 or >= 0xD0 and <= 0xD7) { i += 2; continue; }
                var length = (bytes[i + 2] << 8) | bytes[i + 3];
                if (marker is >= 0xC0 and <= 0xCF && marker is not 0xC4 and not 0xC8 and not 0xCC)
                {
                    var height = (bytes[i + 5] << 8) | bytes[i + 6];
                    var width = (bytes[i + 7] << 8) | bytes[i + 8];
                    return width > 0 && height > 0 ? new OfficeImage(bytes, "image/jpeg", width, height) : null;
                }
                if (length < 2) return null;
                i += 2 + length;
            }
        }

        return null;
    }

    /// <summary>MIME части OpenXml: AddImagePart принимает строку contentType.</summary>
    public static string PartType(string contentType) => contentType switch
    {
        "image/png" => "image/png",
        "image/gif" => "image/gif",
        "image/bmp" => "image/bmp",
        _ => "image/jpeg",
    };

    /// <summary>Вписывает картинку в коробку (EMU) с сохранением пропорций, без увеличения.</summary>
    public static (long Cx, long Cy) Fit(long boxCx, long boxCy, int widthPx, int heightPx)
    {
        const long emuPerPx = 914_400 / 96;
        var cx = widthPx * emuPerPx;
        var cy = heightPx * emuPerPx;
        var scale = Math.Min(1.0, Math.Min(boxCx / (double)cx, boxCy / (double)cy));
        return ((long)(cx * scale), (long)(cy * scale));
    }

    private static int Be32(byte[] bytes, int offset) =>
        (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
}
