using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.RinkBoard.App;
using Jellyfin.Plugin.RinkBoard.Audio;
using Jellyfin.Plugin.RinkBoard.Board;
using Jellyfin.Plugin.RinkBoard.Logs;
using Jellyfin.Plugin.RinkBoard.Web;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RinkBoard.Api;

/// <summary>
/// The Rink Board editor page and API, at <c>/RinkBoard/</c>. The routes match the Rink Board
/// app's local server, so the same editor and app work with either. Tablets only read the board
/// and download its songs, which any signed-in Jellyfin user may do (so a tablet can sign in with
/// Quick Connect as an ordinary user). Everything else needs an administrator: a signed-in admin
/// (the editor) or an API key.
/// </summary>
[ApiController]
[Route("RinkBoard")]
public partial class RinkBoardController : ControllerBase
{
    private const long MaxUploadBytes = 300L * 1024 * 1024;
    private const long MaxAppBytes = 200L * 1024 * 1024;
    private const int SearchPageSize = 60;

    // Jellyfin gives administrators and API keys this role.
    private const string AdministratorRole = "Administrator";

    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".aac"] = "audio/aac",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".opus"] = "audio/ogg",
        [".flac"] = "audio/flac",
        [".aif"] = "audio/aiff",
        [".aiff"] = "audio/aiff",
    };

    private readonly BoardStore _board;
    private readonly TrackAnalyzer _analyzer;
    private readonly AppReleases _app;
    private readonly DeviceLogs _logs;
    private readonly WebCopies _webCopies;
    private readonly ILibraryManager _library;
    private readonly IMediaEncoder _encoder;
    private readonly ILogger<RinkBoardController> _logger;

    public RinkBoardController(
        BoardStore board,
        TrackAnalyzer analyzer,
        AppReleases app,
        DeviceLogs logs,
        WebCopies webCopies,
        ILibraryManager library,
        IMediaEncoder encoder,
        ILogger<RinkBoardController> logger)
    {
        _board = board;
        _analyzer = analyzer;
        _app = app;
        _logs = logs;
        _webCopies = webCopies;
        _library = library;
        _encoder = encoder;
        _logger = logger;
    }

    private static Configuration.PluginConfiguration Config => Plugin.Instance?.Configuration ?? new();

    private static string? UploadFolder =>
        Config.UploadFolder.Trim().Trim('"', '\'') is { Length: > 0 } folder ? Path.GetFullPath(folder) : null;

    /// <summary>
    /// What's wrong with the upload folder setting, in words an admin can act on; null when
    /// clips can be saved there and Jellyfin will pick them up.
    /// </summary>
    private string? UploadFolderProblem()
    {
        var folder = UploadFolder;
        if (folder is null)
        {
            return "No upload folder is set. Set one in Dashboard → Plugins → Rink Board.";
        }

        if (!Directory.Exists(folder))
        {
            return $"Jellyfin can't find the upload folder \"{folder}\". Check that it exists. If Jellyfin runs in Docker, "
                + "use the folder's path inside the container (the right-hand side of its volume mapping, for example /media/rinkboard), "
                + "not the path on the server's own disk.";
        }

        try
        {
            var probe = Path.Combine(folder, $".rinkboard-write-test-{Guid.NewGuid():N}");
            System.IO.File.WriteAllBytes(probe, []);
            System.IO.File.Delete(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Jellyfin can't save files in \"{folder}\". Give the account Jellyfin runs as write access to that folder "
                + "(in Docker, check the volume isn't mounted read-only).";
        }

        if (!_library.GetVirtualFolders().Any(v => v.Locations.Any(l => folder == Path.GetFullPath(l) || IsInside(folder, Path.GetFullPath(l)))))
        {
            return $"\"{folder}\" isn't in a Jellyfin library, so clips saved there wouldn't show up. "
                + "Add it (or a folder above it) to a music library in Dashboard → Libraries.";
        }

        return null;
    }

    /// <summary>The board editor. It signs in with the admin's Jellyfin account itself.</summary>
    [HttpGet("")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Text.Html)]
    public ActionResult Editor()
    {
        // The editor calls the API with relative paths, so it must be served from ".../RinkBoard/".
        if (!Request.Path.Value!.EndsWith('/'))
        {
            return Redirect($"{Request.PathBase}{Request.Path}/");
        }

        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.RinkBoard.Web.index.html")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var html = reader.ReadToEnd().Replace(
            "<script>",
            "<script>window.RINKBOARD_HOST = 'jellyfin';</script>\n<script>",
            StringComparison.Ordinal);
        Response.Headers.CacheControl = "no-cache";
        return Content(html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// The board player for web browsers (the Rink Board app built for the web). It signs in to Jellyfin
    /// itself, like the tablets.
    /// </summary>
    [HttpGet("play")]
    [HttpGet("play/{**path}")]
    [AllowAnonymous]
    public ActionResult Player([FromRoute] string? path)
    {
        // The player loads its files relative to ".../RinkBoard/play/".
        if (string.IsNullOrEmpty(path) && !Request.Path.Value!.EndsWith('/'))
        {
            return Redirect($"{Request.PathBase}{Request.Path}/{Request.QueryString}");
        }

        if (!WebPlayer.Included)
        {
            return Content("This build of the Rink Board plugin doesn't include the web player.", "text/plain");
        }

        // Always checked with the server, so a plugin update reaches open browsers on their next load.
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.ETag = WebPlayer.ETag;
        if (Request.Headers.IfNoneMatch == WebPlayer.ETag)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        var file = WebPlayer.Get(path ?? string.Empty, $"{Request.PathBase}/RinkBoard/play/");
        return file is { } f ? File(f.Bytes, f.ContentType) : NotFound();
    }

    [HttpGet("api/health")]
    [AllowAnonymous]
    public ActionResult Health() => Ok(new { ok = true, host = "jellyfin" });

    /// <summary>What this host supports, so the editor shows the right tools.</summary>
    [HttpGet("api/info")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult Info()
    {
        var problem = UploadFolderProblem();
        return Ok(new { mode = "jellyfin", upload = problem is null, uploadProblem = problem, uploadFolder = UploadFolder, transfer = true, jellyfin = true, analysis = true, appUpdates = true, deviceLogs = true, webPlayer = WebPlayer.Included });
    }

    [HttpGet("api/board")]
    [Authorize]
    public async Task<ActionResult> GetBoard([FromQuery] string? since)
    {
        var board = await _board.LoadAsync().ConfigureAwait(false);
        if (since is not null && since == board["version"]?.ToJsonString())
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        Response.Headers.CacheControl = "no-store";
        return Content(board.ToJsonString(), "application/json; charset=utf-8");
    }

    [HttpPut("api/board")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> PutBoard([FromBody] JsonObject input)
    {
        try
        {
            var saved = await _board.SaveAsync(input).ConfigureAwait(false);
            return Content(saved.ToJsonString(), "application/json; charset=utf-8");
        }
        catch (BoardConflictException e)
        {
            return Conflict(new { error = e.Message });
        }
        catch (ArgumentException e)
        {
            return BadRequest(new { error = e.Message });
        }
    }

    /// <summary>
    /// A page of songs in the music libraries chosen in the plugin settings, newest first
    /// (<paramref name="sort"/> "new") or by name. <c>X-More: 1</c> says another page follows.
    /// </summary>
    [HttpGet("api/search")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult Search([FromQuery] string? q, [FromQuery] string? sort, [FromQuery] int start = 0)
    {
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            StartIndex = Math.Max(0, start),
            Limit = SearchPageSize + 1, // one extra to tell whether there's another page
            OrderBy = sort == "new"
                ? [(ItemSortBy.DateCreated, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending)]
                : [(ItemSortBy.SortName, SortOrder.Ascending)],
            AncestorIds = Config.LibraryIds.Select(id => Guid.TryParse(id, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray(),
        };
        if (!string.IsNullOrWhiteSpace(q))
        {
            query.SearchTerm = q.Trim();
        }

        var uploads = UploadFolder;
        var found = _library.GetItemList(query);
        if (found.Count > SearchPageSize)
        {
            Response.Headers["X-More"] = "1";
        }

        var items = found.Take(SearchPageSize).OfType<MediaBrowser.Controller.Entities.Audio.Audio>().Select(a => new
        {
            itemId = a.Id.ToString("N"),
            trackName = a.Name,
            artist = a.Artists.Count > 0 ? string.Join(", ", a.Artists) : string.Join(", ", a.AlbumArtists),
            album = a.Album ?? string.Empty,
            durationMs = a.RunTimeTicks is { } t ? (long)Math.Round(t / 10000.0) : 0,
            source = uploads is not null && IsInside(a.Path, uploads) ? "local" : "jellyfin",
        });
        return Ok(items);
    }

    /// <summary>
    /// The song's file, with range support so tablets and the editor preview can seek. Users who
    /// aren't administrators only get songs that are on the board.
    /// </summary>
    [HttpGet("api/audio/{itemId}")]
    [HttpHead("api/audio/{itemId}")]
    [Authorize]
    public async Task<ActionResult> GetAudio([FromRoute] string itemId)
    {
        if (!User.IsInRole(AdministratorRole) && !await _board.UsesItemAsync(itemId).ConfigureAwait(false))
        {
            return Forbid();
        }

        var path = AudioPath(itemId);
        if (path is null)
        {
            return NotFound(new { error = "not found" });
        }

        var mime = MimeByExtension.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream");
        return PhysicalFile(path, mime, enableRangeProcessing: true);
    }

    /// <summary>
    /// A smaller copy of the song for the web player to save in a browser (see <see cref="WebCopies"/>),
    /// made on the first request. Same access as the song itself.
    /// </summary>
    [HttpGet("api/audio/{itemId}/web")]
    [Authorize]
    public async Task<ActionResult> GetWebAudio([FromRoute] string itemId)
    {
        if (!User.IsInRole(AdministratorRole) && !await _board.UsesItemAsync(itemId).ConfigureAwait(false))
        {
            return Forbid();
        }

        var path = AudioPath(itemId);
        if (path is null)
        {
            return NotFound(new { error = "not found" });
        }

        var file = await _webCopies.GetAsync(itemId, path, _encoder.EncoderPath).ConfigureAwait(false);
        var mime = file == path ? MimeByExtension.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream") : "audio/mp4";
        return PhysicalFile(file, mime, enableRangeProcessing: true);
    }

    /// <summary>
    /// Where the song's sound starts and ends and where its hook is. Like the songs themselves, users who
    /// aren't administrators (the web player signed in as a tablet user) only get songs on the board.
    /// </summary>
    [HttpGet("api/analysis/{itemId}")]
    [Authorize]
    public async Task<ActionResult> GetAnalysis([FromRoute] string itemId, CancellationToken ct)
    {
        if (!User.IsInRole(AdministratorRole) && !await _board.UsesItemAsync(itemId).ConfigureAwait(false))
        {
            return Forbid();
        }

        var path = AudioPath(itemId);
        if (path is null)
        {
            return NotFound(new { error = "not found" });
        }

        var edges = await _analyzer.AnalyzeAsync(itemId, path, _encoder.EncoderPath, ct).ConfigureAwait(false);
        // Spelled out: Jellyfin's JSON settings would capitalize the record's property names.
        return edges is null
            ? NotFound(new { error = "could not read this file" })
            : Ok(new { leadMs = edges.LeadMs, endMs = edges.EndMs, totalMs = edges.TotalMs, hookMs = edges.HookMs, lufs = edges.Lufs, peakDb = edges.PeakDb });
    }

    /// <summary>
    /// Saves an uploaded clip into the upload folder and asks Jellyfin to scan it, so it shows
    /// up in search a few seconds later.
    /// </summary>
    [HttpPost("api/upload")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [RequestSizeLimit(MaxUploadBytes)]
    public async Task<ActionResult> Upload([FromQuery] string? name, CancellationToken ct)
    {
        if (UploadFolderProblem() is { } problem)
        {
            return BadRequest(new { error = problem });
        }

        var folder = UploadFolder!;

        var tmp = Path.Combine(folder, $".rinkboard-upload-{Guid.NewGuid():N}");
        string? ext;
        try
        {
            await using (var file = System.IO.File.Create(tmp))
            {
                await Request.Body.CopyToAsync(file, ct).ConfigureAwait(false);
            }

            ext = SniffExtension(tmp);
            if (ext is null)
            {
                System.IO.File.Delete(tmp);
                return StatusCode(StatusCodes.Status415UnsupportedMediaType, new { error = "That doesn't look like an audio file (MP3, M4A, WAV, OGG, FLAC or AIFF)." });
            }
        }
        catch
        {
            System.IO.File.Delete(tmp);
            throw;
        }

        var baseName = SafeName(name);
        var target = Path.Combine(folder, baseName + ext);
        for (var i = 2; System.IO.File.Exists(target); i++)
        {
            target = Path.Combine(folder, $"{baseName} ({i}){ext}");
        }

        System.IO.File.Move(tmp, target);
        _logger.LogInformation("Rink Board: uploaded {Path}", target);
        _ = RescanAsync(folder);
        return Ok(new { name = Path.GetFileNameWithoutExtension(target), pending = true });
    }

    /// <summary>
    /// The board with all its audio, as one zip (the same format the Rink Board app's local mode
    /// exports and imports).
    /// </summary>
    [HttpGet("api/export")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> Export(CancellationToken ct)
    {
        var path = await new BoardTransfer(_board, _library, _logger).ExportAsync(UploadFolder, ct).ConfigureAwait(false);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        return File(stream, "application/zip", "rinkboard-board.zip");
    }

    /// <summary>
    /// Replaces the board with an exported one, from this plugin or from the app's local mode.
    /// Files Jellyfin doesn't have yet go into the upload folder and are scanned in first.
    /// </summary>
    [HttpPost("api/import")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [DisableRequestSizeLimit]
    public async Task<ActionResult> Import(CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"rinkboard-import-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var file = System.IO.File.Create(tmp))
            {
                await Request.Body.CopyToAsync(file, ct).ConfigureAwait(false);
            }

            var result = await new BoardTransfer(_board, _library, _logger)
                .ImportAsync(tmp, UploadFolder, UploadFolderProblem(), SafeName, SniffExtension, ct)
                .ConfigureAwait(false);
            return Ok(new { ok = true, version = result.Version, added = result.AddedFiles, reused = result.ReusedSongs, missing = result.MissingCues });
        }
        catch (InvalidDataException e)
        {
            return BadRequest(new { error = e.Message });
        }
        finally
        {
            System.IO.File.Delete(tmp);
        }
    }

    /// <summary>Deletes an uploaded clip. Only files in the upload folder, and not while a cue uses them.</summary>
    [HttpDelete("api/library/{itemId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> DeleteUpload([FromRoute] string itemId)
    {
        var folder = UploadFolder;
        var path = AudioPath(itemId);
        if (folder is null || path is null || !IsInside(path, folder))
        {
            return NotFound(new { error = "Only clips uploaded through Rink Board can be deleted here." });
        }

        if (await _board.UsesItemAsync(itemId).ConfigureAwait(false))
        {
            return Conflict(new { error = "A cue on the board still uses this clip. Remove the cue first." });
        }

        // Through Jellyfin, so the library entry goes with the file. A rescan wouldn't drop it
        // once the folder is empty: Jellyfin skips empty library folders (they might be an
        // unplugged drive).
        _library.DeleteItem(_library.GetItemById(Guid.Parse(itemId))!, new DeleteOptions { DeleteFileLocation = true });
        return NoContent();
    }

    /// <summary>
    /// The app build a device should run, given the processor types it supports (best first, as Android lists
    /// them); 204 when none is published. Devices download it when its checksum is new to them.
    /// </summary>
    [HttpGet("api/app")]
    [Authorize]
    public ActionResult GetApp([FromQuery] string? abis)
    {
        var release = _app.ForDevice((abis ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Response.Headers.CacheControl = "no-store";
        return release is null ? NoContent() : Ok(AppJson(release));
    }

    [HttpGet("api/app/{abi}.apk")]
    [Authorize]
    public ActionResult GetAppFile([FromRoute] string abi) =>
        _app.Get(abi) is null
            ? NotFound(new { error = "not found" })
            : PhysicalFile(_app.ApkPath(abi), "application/vnd.android.package-archive", enableRangeProcessing: true);

    /// <summary>Every published app build, for the editor.</summary>
    [HttpGet("api/app/all")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult GetAppReleases() => Ok(_app.All().Select(AppJson));

    /// <summary>
    /// Publishes an APK (the request body) as the build for the processor type it contains, replacing the
    /// older one. <paramref name="version"/> is a label for people; devices check the version in the file.
    /// </summary>
    [HttpPost("api/app")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [RequestSizeLimit(MaxAppBytes)]
    public async Task<ActionResult> UploadApp([FromQuery] string? version, CancellationToken ct)
    {
        try
        {
            var release = await _app.SaveAsync(Request.Body, version, ct).ConfigureAwait(false);
            _logger.LogInformation("Rink Board: published app {Version} for {Abi}", release.Version, release.Abi);
            return Ok(AppJson(release));
        }
        catch (InvalidDataException e)
        {
            return BadRequest(new { error = e.Message });
        }
    }

    [HttpDelete("api/app/{abi}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult DeleteApp([FromRoute] string abi) =>
        _app.Delete(abi) ? NoContent() : NotFound(new { error = "not found" });

    /// <summary>
    /// New lines from a device's log (the request body, plain text). Any signed-in user may send them, since
    /// devices sign in as ordinary users; only administrators can read them.
    /// </summary>
    [HttpPost("api/logs")]
    [Authorize]
    [RequestSizeLimit(DeviceLogs.MaxUploadBytes)]
    public async Task<ActionResult> PostLog([FromQuery] string? device, [FromQuery] string? model, [FromQuery] string? version, CancellationToken ct)
    {
        if (DeviceLogs.FileId(device) is not { } id)
        {
            return BadRequest(new { error = "device is required" });
        }

        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        await _logs.AppendAsync(id, model, version, User.Identity?.Name ?? string.Empty, text, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>The devices that have sent logs, most recently heard from first.</summary>
    [HttpGet("api/logs")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult GetLogs() => Ok(_logs.All().Select(DeviceJson));

    /// <summary>One device's log as plain text, oldest line first.</summary>
    [HttpGet("api/logs/{device}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult GetLog([FromRoute] string device)
    {
        if (_logs.Get(device) is null)
        {
            return NotFound(new { error = "not found" });
        }

        Response.Headers.CacheControl = "no-store";
        var path = _logs.LogPath(device);
        return System.IO.File.Exists(path) ? PhysicalFile(path, "text/plain; charset=utf-8") : Content(string.Empty, "text/plain");
    }

    [HttpDelete("api/logs/{device}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult DeleteLog([FromRoute] string device) =>
        _logs.Delete(device) ? NoContent() : NotFound(new { error = "not found" });

    private static object DeviceJson(DeviceInfo d) =>
        new { id = d.Id, model = d.Model, version = d.Version, user = d.User, lastSeen = d.LastSeen, size = d.Size };

    // Spelled out: Jellyfin's JSON settings would capitalize the record's property names.
    private static object AppJson(AppRelease r) =>
        new { abi = r.Abi, version = r.Version, sha256 = r.Sha256, size = r.Size, uploaded = r.Uploaded, url = $"api/app/{r.Abi}.apk" };

    private string? AudioPath(string itemId)
    {
        if (!Guid.TryParse(itemId, out var id))
        {
            return null;
        }

        return _library.GetItemById(id) is MediaBrowser.Controller.Entities.Audio.Audio { Path: { } path } && System.IO.File.Exists(path)
            ? path
            : null;
    }

    private static int _scanGeneration;

    /// <summary>
    /// Starts Jellyfin's library scan (as Dashboard → Scan does) a moment after the last upload,
    /// so a batch of uploads shares one scan. Scanning just the upload folder isn't
    /// reliable: Jellyfin skips a library folder that was empty when the library was set up.
    /// </summary>
    private async Task RescanAsync(string folder)
    {
        var generation = Interlocked.Increment(ref _scanGeneration);
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        if (generation != Volatile.Read(ref _scanGeneration))
        {
            return; // a newer upload will start the scan
        }

        if (!_library.GetVirtualFolders().Any(v => v.Locations.Any(l => folder == Path.GetFullPath(l) || IsInside(folder, Path.GetFullPath(l)))))
        {
            _logger.LogWarning("Rink Board: upload folder {Folder} isn't in a Jellyfin library, so uploads won't show up", folder);
            return;
        }

        _library.QueueLibraryScan();
    }

    private static bool IsInside(string path, string folder) =>
        Path.GetFullPath(path).StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string SafeName(string? name)
    {
        var cleaned = UnsafeChars().Replace(name ?? string.Empty, " ").Trim().Trim('.');
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80].Trim();
        }

        return cleaned.Length == 0 ? "Clip" : cleaned;
    }

    /// <summary>The file's audio type from its first bytes, as an extension, or null if it isn't audio.</summary>
    private static string? SniffExtension(string path)
    {
        var head = new byte[12];
        int read;
        using (var f = System.IO.File.OpenRead(path))
        {
            read = f.Read(head, 0, head.Length);
        }

        bool At(int offset, string ascii) =>
            read >= offset + ascii.Length && Encoding.ASCII.GetString(head, offset, ascii.Length) == ascii;

        if (At(0, "ID3") || (read >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0 && (head[1] & 0x06) != 0))
        {
            return ".mp3";
        }

        if (read >= 2 && head[0] == 0xFF && (head[1] & 0xF6) == 0xF0)
        {
            return ".aac";
        }

        return At(4, "ftyp") ? ".m4a"
            : At(0, "RIFF") && At(8, "WAVE") ? ".wav"
            : At(0, "OggS") ? ".ogg"
            : At(0, "fLaC") ? ".flac"
            : At(0, "FORM") && (At(8, "AIFF") || At(8, "AIFC")) ? ".aiff"
            : null;
    }

    [GeneratedRegex(@"[\\/:*?""<>|\x00-\x1f]+")]
    private static partial Regex UnsafeChars();
}
