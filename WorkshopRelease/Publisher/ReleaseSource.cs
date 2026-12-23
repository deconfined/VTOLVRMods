using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WorkshopPublisher;

internal sealed class ReleaseSource
{
    private const string Releases = "repos/deconfined/VTOLVRMods/releases";
    private readonly string root;
    public IReadOnlyList<string> ReleaseNames { get; }

    public ReleaseSource(string root)
    {
        this.root = Path.GetFullPath(root);
        using var file = File.OpenRead(Path.Combine(this.root, "ReleaseMods.json"));
        var names = JsonSerializer.Deserialize<string[]>(file);
        if (names is not { Length: > 0 }) throw new InvalidDataException("Empty ReleaseMods.json.");
        ValidateSelection(names);
        ReleaseNames = Array.AsReadOnly(names);
    }

    internal static bool IsModName(string name) => !string.IsNullOrEmpty(name) &&
        Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_-]*(?:\.[A-Za-z0-9_-]+)*\z") &&
        !Regex.IsMatch(name, @"\A(?:(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|\z)|(?:Publisher|tests|WorkshopRelease)\z)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void ValidateSelection(IReadOnlyList<string> names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (!IsModName(name)) throw new ArgumentException($"Unsafe mod name: '{name}'.");
            if (!seen.Add(name)) throw new ArgumentException($"Duplicate mod name: '{name}'.");
        }
    }

    // Only direct children with fixed or validated names may be resolved here.
    internal static string SourcePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        if ((Directory.Exists(path) || File.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"Linked source files and folders are not allowed: {path}");
        return path;
    }

    internal static string ProjectFolder(string root, string name)
    {
        var parent = Directory.GetParent(root) ?? throw new InvalidDataException("Missing repository root.");
        var folder = SourcePath(parent.FullName, Inventory.RequireName(name));
        if (!File.Exists(SourcePath(folder, name + ".csproj")) || !File.Exists(SourcePath(folder, "item.json")))
            throw new InvalidDataException($"Expected {name}.csproj and item.json in {folder}.");
        return folder;
    }

    public async Task StageAsync(IReadOnlyList<string> names, Action<string> log)
    {
        // Specify the source explicitly: an older checkout's script defaults to building locally.
        string[] args = ["-NoProfile", "-NonInteractive", "-File", Path.Combine(root, "stage_workshop_release.ps1"), "-FromGitHub"];
        if (names.Count != 0)
        {
            ValidateSelection(names);
            foreach (var name in names)
                if (!ReleaseNames.Contains(name)) throw new ArgumentException($"Unknown mod: {name}. Use a name from ReleaseMods.json.");
            args = [.. args, "-Mod", string.Join(',', names)];
        }
        await RunAsync("pwsh", args, TimeSpan.FromMinutes(10), log);
    }

    private sealed record Release(string tag_name, string? body, bool draft, bool prerelease);

    // One paginated inventory for the batch. Keep all stable versions so a staged
    // release is checked against its own tag, not a newer build of the same mod.
    internal async Task<GitHubReleases> ReleaseAssetsAsync()
    {
        try
        {
            var inventory = await RunAsync("gh",
                ["api", $"{Releases}?per_page=100", "--paginate", "--jq",
                    ".[] | {tag_name, draft, prerelease, assets: [.assets[] | {name, digest}]} | @json"],
                TimeSpan.FromMinutes(1));
            return new GitHubReleases(inventory);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException or JsonException)
        {
            throw new InvalidOperationException($"Cannot verify GitHub releases. Check your connection and gh auth status. {ex.Message}", ex);
        }
    }

    public async Task<string> NotesAsync(Package package)
    {
        if (package.Version is not { } version) return "";
        // Staging accepts vX.Y.Z only for the matching X.Y.Z.0 assembly.
        if (version.Build < 0 || version.Revision > 0) return $"v{version}";
        var tag = $"v{version.ToString(3)}";
        if (!IsModName(package.Name)) return tag;

        var directory = SourcePath(ProjectFolder(root, package.Name), "ChangeNotes");
        var file = SourcePath(directory, tag + ".txt");
        if (File.Exists(file))
        {
            var notes = ChangeNotes.Plain(await File.ReadAllTextAsync(file));
            if (notes.Length != 0) return notes;
        }

        try
        {
            var releaseTag = $"{package.Name}/{tag}";
            var endpoint = $"{Releases}/tags/{Uri.EscapeDataString(releaseTag)}";
            var json = await RunAsync("gh", ["api", endpoint], TimeSpan.FromSeconds(15));
            return ReleaseNotes(package.Name, tag, json);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException or JsonException)
        {
            return tag; // A missing note never substitutes for release verification.
        }
    }

    internal static string ReleaseNotes(string name, string tag, string json)
    {
        var release = JsonSerializer.Deserialize<Release>(json);
        return release is { draft: false, prerelease: false, body: { } body } && release.tag_name == $"{name}/{tag}"
            ? ChangeNotes.FromRelease(tag, body) : tag;
    }

    private async Task<string> RunAsync(string command, string[] args, TimeSpan timeout, Action<string>? log = null)
    {
        // Neither process startup nor the output pumps should occupy the WPF dispatcher.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        start.Environment["NO_COLOR"] = "1";

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {command}.");
        process.StandardInput.Close();
        var output = log == null ? process.StandardOutput.ReadToEndAsync() : LogAsync(process.StandardOutput, log);
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await Task.WhenAll(output, error, process.WaitForExitAsync()).WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{command} timed out after {timeout}.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{command} failed (exit {process.ExitCode}): {error.Result.Trim()}");
        return output.Result;
    }

    private static async Task<string> LogAsync(StreamReader reader, Action<string> log)
    {
        while (await reader.ReadLineAsync() is { } line) log(line);
        return "";
    }
}
