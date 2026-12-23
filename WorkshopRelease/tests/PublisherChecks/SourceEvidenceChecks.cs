using System.Diagnostics;
using System.IO;
using System.Text;

namespace WorkshopPublisher;

internal static class SourceEvidenceChecks
{
    internal static void Run(string sandbox)
    {
        var root = Directory.CreateDirectory(Path.Combine(sandbox, "Source evidence (offline)")).FullName;
        try { CheckRepository(root); }
        finally
        {
            // Git for Windows makes loose objects read-only. Allow the test sandbox to be deleted.
            var objects = new DirectoryInfo(Path.Combine(root, ".git", "objects"));
            if (objects.Exists)
                foreach (var file in objects.EnumerateFiles("*", SearchOption.AllDirectories))
                    if (file.IsReadOnly) file.IsReadOnly = false;
        }
    }

    private static void CheckRepository(string root)
    {
        const string tag = "Example/v1.2.3";
        SourceEvidence Inspect(string release = tag, string? installed = null) =>
            SourceEvidence.Inspect(root, "Example", release, installed);
        static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
        Expect(!Inspect().Known, "An exported source folder has no Git history");

        var history = new StringBuilder();
        string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "no-global-config");
            start.Environment["GIT_ALLOW_PROTOCOL"] = "none";
            if (args[0] != "init") start.ArgumentList.Add("--git-dir=.git");
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (args[0] == "fast-import") process.StandardInput.Write(history);
            process.StandardInput.Close();
            if (!process.WaitForExit(10000))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("Fixture Git timed out: " + args[0]);
            }
            Expect(process.ExitCode == 0, "Fixture Git failed: " + args[0] + " " + error.Result);
            return output.Result.Trim();
        }

        Git("init", "--template=", "--initial-branch=main", "--object-format=sha1", ".");
        Git("config", "--local", "core.autocrlf", "false");
        Git("config", "--local", "core.excludesFile", Path.Combine(root, "no-excludes"));
        const string identity = "Fixture <offline@example.invalid> 1700000000 +0000";
        void Data(string value) => history.Append($"data {Encoding.UTF8.GetByteCount(value)}\n{value}\n");
        void Commit(string branch, int mark, string parents = "")
        {
            history.Append($"commit refs/heads/{branch}\nmark :{mark}\ncommitter {identity}\n");
            Data("Fixture " + branch);
            history.Append(parents);
        }
        void FileAt(string path, string data)
        {
            history.Append("M 100644 inline " + path + "\n");
            Data(data);
        }

        // The release is on the second parent of the merge. Only its line endings changed on import.
        Commit("legacy", 1);
        FileAt("Example/Main.cs", "class Main {}\r\n");
        FileAt("Example/Example.csproj", "<Project />\n");
        FileAt("Example/Art/store.glb", "\0model");
        history.Append($"\ntag {tag}\nfrom :1\ntagger {identity}\n");
        Data("Release");
        Commit("other", 2);
        FileAt("Other/Main.cs", "class Other {}\n");
        history.Append('\n');
        Commit("main", 3, "from :2\nmerge :1\n");
        FileAt("Example/Main.cs", "class Main {}\n");
        FileAt("Example/Example.csproj", "<Project />\n");
        FileAt("Example/Art/store.glb", "\0model");
        FileAt("Example/workshop.json", "{}\n");
        history.Append("\nreset refs/remotes/origin/main\nfrom :3\n\n");
        Commit("local", 4, "from :3\n");
        FileAt("Example/Example.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        FileAt("Directory.Build.targets", "<Project />\n");
        history.Append("\nreset refs/tags/Example/v1.2.4\nfrom :4\n\n");
        Commit("prepared", 5, "from :4\n");
        FileAt("Example/Art/store.glb", "\0replacement");
        history.Append("\ndone\n");
        Git("fast-import", "--quiet", "--done");
        Git("read-tree", "HEAD");
        Git("checkout-index", "--all");
        var release = Git("rev-parse", "legacy");
        var main = Git("rev-parse", "main");
        var local = Git("rev-parse", "local");
        Expect(!Inspect("Example/v9.0.0").Known && !Inspect("Example/v1.2.4").Known,
            "Missing and non-ancestor releases must not be treated as clean");
        Expect(!Inspect(installed: new string('a', 40)).Known, "An unavailable installed commit needs review");
        Expect(Inspect(installed: local) is { Known: true, Unreleased: true },
            "An installed commit outside release history must not be preapproved");

        void Write(string path, string content)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        foreach (var path in new[] { "Example/workshop.json", "Example/thumbnail.png", "Example/ChangeNotes/v1.2.4.txt",
            "Example/README.md", "Example/WORKSHOP_GUIDE.txt", "Example/obj/Debug/Auto.cs", "Example/bin/output.dll",
            "Other/Main.cs", "WorkshopRelease/Publisher/Program.cs" }) Write(path, "not shipped");
        var clean = Inspect(installed: release);
        Expect(clean is { Known: true, Unreleased: false } && clean.Details.Contains(release) && clean.Details.Contains(main),
            "Unrelated changes or migrated line endings affected source evidence: " + clean);

        Git("read-tree", "-m", "-u", "main", "local");
        Git("symbolic-ref", "HEAD", "refs/heads/local");
        var changed = Inspect();
        Expect(changed is { Known: true, Unreleased: true } && changed.Details.Contains("Example/Example.csproj") &&
            changed.Details.Contains("Directory.Build.targets") && changed.Details.Contains("unpushed") && changed.Details.Contains(local)
            && !changed.Details.Contains("Example/Main.cs"), "Unpushed project/build changes were misreported: " + changed);

        Git("read-tree", "-m", "-u", "local", "prepared");
        Write("Example/Main.cs", "class Main { int a; }\n");
        Write("Example/New source.cs", "class Added {}\n");
        Write("Example/Art/thumbnail.png", "embedded model texture");
        var dirty = Inspect();
        Expect(dirty is { Known: true, Unreleased: true } && dirty.Details.Contains("staged: Example/Art/store.glb") &&
            dirty.Details.Contains("unstaged: Example/Main.cs") && dirty.Summary.Contains("2 untracked") &&
            dirty.Details.Contains("Example/Art/thumbnail.png") && dirty.Details.Contains("Example/New source.cs"),
            "Staged model, local edit or untracked source not identified: " + dirty);
        Expect(dirty == Inspect(), "Unchanged checkout produced unstable evidence");
        Write("Example/Main.cs", "class Main { int b; }\n");
        Expect(dirty != Inspect(), "An approval survived an edit to the same dirty source file");
        Write(".git/shallow", main + "\n");
        Expect(!Inspect().Known, "Incomplete history must not be classified as known");
    }
}
