using System.Diagnostics;
using Jellyfin.Plugin.RinkBoard.Audio;

namespace Jellyfin.Plugin.RinkBoard.Tests;

/// <summary>Needs ffmpeg on the PATH (Jellyfin ships its own); skipped without it.</summary>
public class WebCopiesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rinkboard-test-" + Guid.NewGuid().ToString("N"));

    public WebCopiesTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string? Ffmpeg() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Select(p => Path.Combine(p, "ffmpeg")).FirstOrDefault(File.Exists);

    private string Tone(string name, params string[] encode)
    {
        var path = Path.Combine(_dir, name);
        var psi = new ProcessStartInfo(Ffmpeg()!) { RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=20", "-ac", "2" }.Concat(encode).Append(path))
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return path;
    }

    [Fact]
    public async Task MakesASmallerCopyOnceAndKeepsIt()
    {
        if (Ffmpeg() is not { } ffmpeg)
        {
            return;
        }

        var wav = Tone("song.wav");
        var copies = new WebCopies(_dir);
        var first = await copies.GetAsync("abc", wav, ffmpeg);
        Assert.EndsWith(".m4a", first);
        Assert.True(new FileInfo(first).Length < new FileInfo(wav).Length / 4);
        var made = File.GetLastWriteTimeUtc(first);

        // Asked again (twice at once, as a browser saving several songs might): no new encode.
        var again = await Task.WhenAll(copies.GetAsync("abc", wav, ffmpeg), copies.GetAsync("abc", wav, ffmpeg));
        Assert.All(again, p => Assert.Equal(first, p));
        Assert.Equal(made, File.GetLastWriteTimeUtc(first));
    }

    [Fact]
    public async Task SendsTheOriginalWhenItIsAlreadySmall()
    {
        if (Ffmpeg() is not { } ffmpeg)
        {
            return;
        }

        var small = Tone("small.mp3", "-c:a", "libmp3lame", "-b:a", "48k");
        Assert.Equal(small, await new WebCopies(_dir).GetAsync("def", small, ffmpeg));
    }

    [Fact]
    public async Task SendsTheOriginalWhenTheCopyFails()
    {
        var notAudio = Path.Combine(_dir, "notes.txt");
        await File.WriteAllTextAsync(notAudio, "not audio");
        Assert.Equal(notAudio, await new WebCopies(_dir).GetAsync("ghi", notAudio, Ffmpeg() ?? "/nonexistent/ffmpeg"));
    }
}
