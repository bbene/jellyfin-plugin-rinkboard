using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.RinkBoard.Web;

/// <summary>
/// The Rink Board app built for web browsers, embedded in the plugin from its <c>Player/</c> folder
/// (package.sh fills it from the app's web build), so any laptop signed in to Jellyfin can run the board.
/// </summary>
public static class WebPlayer
{
    private const string Prefix = "Jellyfin.Plugin.RinkBoard.Player/";

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json",
        [".wasm"] = "application/wasm",
        [".png"] = "image/png",
        [".ico"] = "image/x-icon",
        [".otf"] = "font/otf",
        [".ttf"] = "font/ttf",
        [".bin"] = "application/octet-stream",
        [".frag"] = "text/plain",
    };

    private static readonly HashSet<string> Files =
        typeof(Plugin).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..])
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether this build of the plugin includes the player.</summary>
    public static bool Included => Files.Contains("index.html");

    /// <summary>Changes with each plugin build, so browsers fetch the player again after an update.</summary>
    public static string ETag { get; } = $"\"{typeof(Plugin).Assembly.GetName().Version}\"";

    /// <summary>
    /// One of the player's files and its content type, or null. The page is given <paramref name="baseHref"/>
    /// as its base address, since Jellyfin can be served under a path of its own.
    /// </summary>
    public static (byte[] Bytes, string ContentType)? Get(string path, string baseHref)
    {
        path = path.TrimStart('/');
        if (path.Length == 0)
        {
            path = "index.html";
        }

        if (!Files.Contains(path))
        {
            return null;
        }

        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(Prefix + path)!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (path == "index.html")
        {
            bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("<base href=\"/RinkBoard/play/\">", $"<base href=\"{baseHref}\">", StringComparison.Ordinal));
        }

        return (bytes, ContentTypes.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream"));
    }
}
