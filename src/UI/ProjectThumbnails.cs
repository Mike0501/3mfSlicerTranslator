using System.Buffers.Binary;
using System.Text.RegularExpressions;
using System.Xml;

namespace Translator;

internal sealed record ProjectThumbnail(int? Plate, string[] Parts);

internal static class ProjectThumbnails
{
    internal static ProjectThumbnail[] Find(string path)
    {
        using var archive = new ProjectArchive(path);
        var plates = archive.Names.Select(name => (Name: name, Match: Regex.Match(name,
                @"\AMetadata/plate_(\d+)(_small)?\.(png|jpe?g)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            .Where(item => item.Match.Success && int.TryParse(item.Match.Groups[1].Value, out _))
            .GroupBy(item => int.Parse(item.Match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(group => group.Key)
            .Select(group => new ProjectThumbnail(group.Key, group.OrderByDescending(item => item.Match.Groups[2].Success)
                .Select(item => item.Name).ToArray())).ToArray();
        if (plates.Length > 0)
            return plates;

        var parts = new List<string>();
        try
        {
            if (archive.Contains(ProjectArchive.RootRelationships))
                foreach (var relationship in archive.ReadXml(ProjectArchive.RootRelationships).Root?.Elements() ?? [])
                {
                    if ((string?)relationship.Attribute("Type") != "http://schemas.openxmlformats.org/package/2006/relationships/metadata/thumbnail" ||
                        (string?)relationship.Attribute("TargetMode") == "External" || (string?)relationship.Attribute("Target") is not string target)
                        continue;
                    target = Uri.UnescapeDataString(target.TrimStart('/'));
                    if (ProjectArchive.IsPartName(target) && archive.Contains(target))
                        parts.Add(target);
                }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or XmlException) { }

        parts.AddRange(archive.Names.Where(name => Path.GetFileNameWithoutExtension(name).Contains("thumbnail", StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg"));
        return parts.Count == 0 ? [] : [new(null, parts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray())];
    }

    internal static Bitmap? Read(string path, ProjectThumbnail thumbnail, CancellationToken token)
    {
        using var archive = new ProjectArchive(path);
        foreach (string part in thumbnail.Parts)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var stream = archive.Open(part, 2 * ProjectArchive.MiB);
                using var data = new MemoryStream();
                byte[] buffer = new byte[8192];
                int read;
                while ((read = stream.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (data.Length + read > 2 * ProjectArchive.MiB)
                        break;
                    data.Write(buffer, 0, read);
                }
                if (read > 0)
                    continue;
                if (!IsSmallImage(data.GetBuffer().AsSpan(0, (int)data.Length)))
                    continue;
                data.Position = 0;
                using Image image = Image.FromStream(data);
                double scale = Math.Min(1, 256d / Math.Max(image.Width, image.Height));
                return new Bitmap(image, Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or System.Runtime.InteropServices.ExternalException) { }
        }
        return null;
    }

    private static bool IsSmallImage(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            data[12..16].SequenceEqual("IHDR"u8))
            return InRange(BinaryPrimitives.ReadUInt32BigEndian(data[16..]), BinaryPrimitives.ReadUInt32BigEndian(data[20..]));

        if (data.Length < 2 || data[0] != 0xff || data[1] != 0xd8)
            return false;
        int offset = 2;
        while (offset + 3 < data.Length && data[offset++] == 0xff)
        {
            byte marker = data[offset++];
            if (marker == 0xff)
            {
                offset--;
                continue;
            }
            if (marker is 0xda or 0xd9)
                return false;
            int size = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            if (size < 2 || size > data.Length - offset)
                return false;
            if (marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 && size >= 7)
                return InRange(BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 3)..]));
            offset += size;
        }
        return false;

        static bool InRange(uint width, uint height) => width is > 0 and <= 2048 && height is > 0 and <= 2048;
    }
}
