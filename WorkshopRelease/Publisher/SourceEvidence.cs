using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WorkshopPublisher;

internal sealed record SourceEvidence(bool Known, bool Unreleased, string Summary, string Details)
{
    internal static SourceEvidence Inspect(string repositoryRoot, string modName, string releaseTag,
        string? installedCommit = null)
    {
        var details = new List<string>();
        bool unreleased = false;
        SourceEvidence Unknown(string reason) => new(false, unreleased, "Source history unknown: " + reason,
            string.Join('\n', details.Append(reason)));

        if (!ReleaseSource.IsModName(modName) || !releaseTag.StartsWith(modName + "/v", StringComparison.Ordinal) ||
            !Regex.IsMatch(releaseTag[(modName.Length + 2)..], @"\A[0-9]+(?:\.[0-9]+){2,3}\z"))
            return Unknown("Expected an exact release tag for this mod.");

        string checking = "the local Git checkout";
        try
        {
            var root = Path.GetFullPath(repositoryRoot);
            if (!Path.Exists(Path.Combine(root, ".git"))) return Unknown("No Git checkout at the repository root.");
            var git = new Repository(root);
            var state = git.Read("rev-parse", "--is-inside-work-tree", "--is-shallow-repository", "HEAD").Split('\n');
            if (state is not ["true", _, var head] || !IsHash(head)) return Unknown("No working tree with a valid HEAD.");
            details.Add("HEAD: " + head);
            checking = "the local release tag " + releaseTag;
            var baseline = git.Read("rev-parse", "--verify", "refs/tags/" + releaseTag + "^{commit}");
            if (!IsHash(baseline)) return Unknown("Invalid release commit for " + releaseTag + ".");
            details.Add($"{releaseTag}: {baseline}");
            if (state[1] != "false") return Unknown("Incomplete checkout. Review with full Git history.");

            checking = "the release history";
            if (!git.Test("merge-base", "--is-ancestor", baseline, head))
                return Unknown(releaseTag + " is not an ancestor of HEAD.");
            if (!Paths(git.Read("ls-tree", "-r", "-z", "--name-only", baseline, "--", modName + "/"))
                .Any(path => Path.GetExtension(path) is ".cs" or ".csproj"))
                return Unknown(releaseTag + " has no source for " + modName + ".");

            // Compare snapshots, not first-parent history: the migrated mod tags are on merged branches.
            var inputs = Inputs(modName);
            string[] Changed(params string[] revisions)
            {
                string[] diff = ["diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--ignore-cr-at-eol",
                    "--ignore-submodules=none", .. revisions];
                var files = new List<string>();
                foreach (var entry in Paths(git.Read([.. diff, "--numstat", "-z", "--", .. inputs])))
                {
                    var fields = entry.Split('\t', 3);
                    if (fields.Length != 3) throw new InvalidDataException();
                    // A zero-line change can still add/delete an empty input or change a file mode.
                    if (fields[0] == "0" && fields[1] == "0" &&
                        git.Test([.. diff, "--quiet", "--", ":(literal)" + fields[2]])) continue;
                    files.Add(fields[2]);
                }
                return files.ToArray();
            }

            checking = "committed changes since " + releaseTag;
            var committed = Changed(baseline, head);
            checking = "the Git index and working files";
            var staged = Changed("--cached", head);
            var unstaged = Changed();
            var index = git.Read(["ls-files", "-v", "--stage", "--others", "--exclude-standard", "-z", "--", .. inputs]);
            var untracked = new List<string>();
            foreach (var entry in Paths(index))
            {
                if (entry.StartsWith("? ", StringComparison.Ordinal)) untracked.Add(entry[2..]);
                else if (!entry.StartsWith("H ", StringComparison.Ordinal))
                    return Unknown("Unmerged, skipped or assume-unchanged input: " + entry[(entry.IndexOf('\t') + 1)..]);
            }

            var changes = new List<string>();
            void Report(string kind, IReadOnlyList<string> files)
            {
                if (files.Count == 0) return;
                unreleased = true;
                changes.Add($"{files.Count} {kind}");
                details.Add($"{kind}: {string.Join(", ", files)}");
            }
            Report("committed", committed);
            Report("staged", staged);
            Report("unstaged", unstaged);
            Report("untracked", untracked);
            if (staged.Length + unstaged.Length + untracked.Count > 0)
            {
                // Bind approval to the index blob IDs and current file bytes, not just the dirty path list.
                using var snapshot = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                snapshot.AppendData(Encoding.UTF8.GetBytes(index));
                foreach (var path in unstaged.Concat(untracked))
                {
                    var file = root;
                    foreach (var part in path.Split('/')) file = ReleaseSource.SourcePath(file, part);
                    if (!Path.Exists(file) && !untracked.Contains(path)) snapshot.AppendData([0]); // deletion
                    else
                    {
                        using var stream = File.OpenRead(file);
                        snapshot.AppendData(SHA256.HashData(stream));
                    }
                }
                details.Add("Local snapshot: " + Convert.ToHexStringLower(snapshot.GetHashAndReset()));
            }
            if (committed.Length != 0)
            {
                checking = "recent commits touching the changed inputs";
                string Recent(params string[] exclusions) => git.Read(["log", "--no-show-signature", "--no-notes",
                    "--format=%H %cs", "-n", "5", baseline + ".." + head, .. exclusions, "--",
                    .. committed.Select(path => ":(literal)" + path)]);
                details.Add("Recent commits touching these paths:\n" + Recent());
                var local = Recent("--not", "--remotes");
                if (local.Length != 0) details.Add("Possibly unpushed (not in local remote-tracking refs):\n" + local);
            }
            if (installedCommit != null)
            {
                if (!IsHash(installedCommit)) return Unknown("Invalid installed commit.");
                details.Add("Installed build reports: " + installedCommit);
                checking = "the reported installed commit in local history";
                if (!git.Test("merge-base", "--is-ancestor", installedCommit, baseline))
                {
                    unreleased = true;
                    changes.Add("installed commit outside release history");
                    details.Add("The reported installed commit is not an ancestor of " + releaseTag + ".");
                }
            }
            var summary = unreleased ? "Unreleased source/build inputs: " + string.Join(", ", changes)
                : "No source/build input changes since " + releaseTag;
            return new(true, unreleased, summary, string.Join('\n', details));
        }
        catch (TimeoutException) { return Unknown("Git timed out checking " + checking + "."); }
        catch (Win32Exception) { return Unknown("Could not run local Git. Check the Git installation."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return Unknown("Could not verify " + checking + ". Check the checkout and local tags.");
        }
    }

    private static bool IsHash(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);
    private static string[] Paths(string output) => output.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    // Keep in sync with the mod build stamp in Directory.Build.targets. item.json and model textures
    // are package inputs; workshop.json, change notes and Workshop previews are published separately.
    private static string[] Inputs(string mod) => [
        $":(icase,glob){mod}/**", ":(icase,glob)Directory.Build.*", "Directory.Packages.props", "Build.ps1",
        "global.json", ":(icase)NuGet.Config", ".editorconfig", ".github/workflows/build.yml", "build/", "Shared/",
        $":(exclude,icase,glob){mod}/.github/**", ":(exclude,icase,glob)**/.gitignore",
        $":(exclude,icase){mod}/workshop.json", $":(exclude,icase){mod}/thumbnail.png",
        $":(exclude,icase){mod}/thumbnail.jpg", $":(exclude,icase){mod}/thumbnail.jpeg",
        ":(exclude,icase,glob)**/ChangeNotes/**", ":(exclude,icase,glob)**/WORKSHOP_GUIDE.txt",
        ":(exclude,icase,glob)**/*.md", ":(exclude,icase,glob)**/docs/**", ":(exclude,icase,glob)**/tests/**/*.ps1",
        ":(exclude,icase,glob)**/bin/**", ":(exclude,icase,glob)**/obj/**", ":(exclude,icase,glob)**/artifacts/**",
        ":(exclude,icase,glob)**/*.dll", ":(exclude,icase,glob)**/*.pdb", ":(exclude,icase,glob)**/*.exe",
        ":(exclude,icase,glob)**/*.user", ":(exclude,icase,glob)**/.vs/**", ":(exclude,icase,glob)**/.vscode/**"
    ];

    private sealed class Repository(string root)
    {
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        internal string Read(params string[] args) => Run(args, false)!;
        internal bool Test(params string[] args) => Run(args, true) != null;

        private string? Run(string[] args, bool test)
        {
            var remaining = TimeSpan.FromSeconds(12) - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException();
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false, true),
                ArgumentList = { "--no-pager", "--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false" }
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["GIT_NO_LAZY_FETCH"] = "1";
            start.Environment["GIT_ALLOW_PROTOCOL"] = "none";
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                Task.WhenAll(output, error, process.WaitForExitAsync()).WaitAsync(remaining).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw;
            }
            if (process.ExitCode == 1 && test) return null;
            if (process.ExitCode != 0) throw new InvalidDataException();
            return output.Result.TrimEnd('\r', '\n').Replace("\r\n", "\n");
        }
    }
}
