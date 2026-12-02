using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.RinkBoard.Audio;

/// <summary>
/// Smaller copies of the board's songs for the web player to save in a browser, which only gets so much
/// room (Safari about 1 GB a site): AAC at 128 kbps, which every browser plays and which sounds the same over
/// a PA. Made with Jellyfin's ffmpeg the first time a song is asked for, then kept in the plugin's data
/// folder until the song's file changes. Tablets keep downloading the original files.
/// </summary>
public sealed class WebCopies
{
    private readonly string _folder;
    private readonly SemaphoreSlim _encoders = new(2, 2); // don't hog the server's CPU
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _making = new();

    public WebCopies(string dataFolder)
    {
        _folder = Path.Combine(dataFolder, "web-audio");
        Directory.CreateDirectory(_folder);
    }

    /// <summary>
    /// The file to send a browser for song <paramref name="itemId"/>: the smaller copy, or the original when
    /// that's already as small (a low-bitrate file) or the copy couldn't be made.
    /// </summary>
    public async Task<string> GetAsync(string itemId, string sourcePath, string ffmpegPath)
    {
        var copy = await CopyAsync(itemId, sourcePath, ffmpegPath).ConfigureAwait(false);
        return copy is not null && new FileInfo(copy).Length < new FileInfo(sourcePath).Length ? copy : sourcePath;
    }

    private async Task<string?> CopyAsync(string itemId, string sourcePath, string ffmpegPath)
    {
        var copy = Path.Combine(_folder, itemId + ".m4a");
        if (File.Exists(copy) && File.GetLastWriteTimeUtc(copy) >= File.GetLastWriteTimeUtc(sourcePath))
        {
            return copy;
        }

        // Browsers save a few songs at once and may ask twice: one encode per song.
        var making = _making.GetOrAdd(itemId, _ => new Lazy<Task<string?>>(() => MakeAsync(copy, sourcePath, ffmpegPath)));
        try
        {
            return await making.Value.ConfigureAwait(false);
        }
        finally
        {
            _making.TryRemove(itemId, out _);
        }
    }

    private async Task<string?> MakeAsync(string copy, string sourcePath, string ffmpegPath)
    {
        await _encoders.WaitAsync().ConfigureAwait(false);
        var part = copy + ".part";
        try
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[]
            {
                "-v", "error", "-nostdin", "-y", "-i", sourcePath, "-map", "0:a:0", "-vn", "-c:a", "aac", "-b:a", "128k",
                "-ac", "2", "-movflags", "+faststart", "-f", "mp4", part,
            })
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi) ?? throw new IOException("could not start ffmpeg");
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(part) || new FileInfo(part).Length == 0)
            {
                return null;
            }

            File.Move(part, copy, overwrite: true);
            return copy;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (File.Exists(part))
            {
                File.Delete(part);
            }

            _encoders.Release();
        }
    }
}
