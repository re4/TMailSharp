using System.Globalization;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using MimeKit;
using TMailSharp.Data;

namespace TMailSharp.Services;

internal static class MailImages
{
    public static async Task<List<string>> PrepareAsync(IDocument document, MimeMessage mime, int maxBytes, CancellationToken ct)
    {
        foreach (var other in document.QuerySelectorAll("[src]:not(img)")) other.RemoveAttribute("src");
        var remote = new List<string>();
        var images = document.QuerySelectorAll("img");
        if (images.Length == 0) return remote;

        // Multipart/related resources can be absent from MimeMessage.Attachments.
        var ids = new Dictionary<string, MimePart>(StringComparer.OrdinalIgnoreCase);
        var locations = new Dictionary<string, MimePart>(StringComparer.Ordinal);
        foreach (var part in mime.BodyParts.OfType<MimePart>())
        {
            if (part.Content is null) continue;
            if (part.ContentId is { Length: > 0 } id) ids.TryAdd(id, part);
            if (part.ContentLocation is { } location) locations.TryAdd(location.OriginalString, part);
        }

        var decoded = new Dictionary<MimePart, string?>();
        // Charge every occurrence so many references to one part cannot expand the stored HTML without bound.
        var remaining = maxBytes;
        foreach (var image in images)
        {
            ct.ThrowIfCancellationRequested();
            var src = image.GetAttribute("src")?.Trim() ?? "";
            var alt = image.GetAttribute("alt") ?? "";
            var part = src.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)
                ? ids.GetValueOrDefault(Uri.UnescapeDataString(src[4..]).Trim('<', '>'))
                : locations.GetValueOrDefault(src);

            string? data = null;
            if (part?.Content is { } content)
            {
                if (!decoded.TryGetValue(part, out data))
                {
                    using var output = new MemoryStream();
                    await content.DecodeToAsync(output, ct);
                    data = RasterData(output.GetBuffer().AsSpan(0, (int)output.Length));
                    decoded.Add(part, data);
                }
            }
            else if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                data = ReadDataUrl(src);
            else if (TryRemoteUrl(src, out var url))
            {
                // The normal HTML response contains no remote image URLs, even for clients without CSP.
                var placeholder = document.CreateElement("span");
                placeholder.SetAttribute("data-remote-image", remote.Count.ToString(CultureInfo.InvariantCulture));
                placeholder.TextContent = alt;
                image.Replace(placeholder);
                remote.Add(url);
                continue;
            }

            if (data is not null && data.Length <= remaining)
            {
                remaining -= data.Length;
                image.Replace(CreateImage(document, data, alt));
            }
            else image.Replace(document.CreateTextNode(alt));
        }
        return remote;
    }

    private static string? ReadDataUrl(string src)
    {
        var comma = src.IndexOf(',');
        if (comma < 0 || !src.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;
        try { return RasterData(Convert.FromBase64String(src[(comma + 1)..])); }
        catch (FormatException) { return null; }
    }

    private static string? RasterData(ReadOnlySpan<byte> bytes)
    {
        // Canonicalize the media type from the bytes, never from a sender-supplied file name or MIME label.
        var format = bytes switch
        {
            [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] => "png",
            [0xff, 0xd8, 0xff, ..] => "jpeg",
            _ when bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) => "gif",
            _ when bytes.StartsWith("RIFF"u8) && bytes.Length >= 12 && bytes[8..].StartsWith("WEBP"u8) => "webp",
            _ => null
        };
        return format is null ? null : $"data:image/{format};base64,{Convert.ToBase64String(bytes)}";
    }

    private static bool TryRemoteUrl(string src, out string url)
    {
        if (src.StartsWith("//", StringComparison.Ordinal)) src = "https:" + src;
        if (Uri.TryCreate(src, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0)
        {
            url = uri.AbsoluteUri;
            return true;
        }
        url = "";
        return false;
    }

    public static string WithRemoteImages(MessageDocument message)
    {
        using var document = new HtmlParser().ParseDocument(message.HtmlBody);
        foreach (var placeholder in document.QuerySelectorAll("span[data-remote-image]"))
        {
            if (int.TryParse(placeholder.GetAttribute("data-remote-image"), CultureInfo.InvariantCulture, out var index)
                && index >= 0 && index < message.RemoteImages.Count)
                placeholder.Replace(CreateImage(document, message.RemoteImages[index], placeholder.TextContent));
        }
        return document.Body?.InnerHtml ?? "";
    }

    private static IElement CreateImage(IDocument document, string src, string alt)
    {
        var image = document.CreateElement("img");
        image.SetAttribute("src", src);
        image.SetAttribute("alt", alt);
        return image;
    }
}
