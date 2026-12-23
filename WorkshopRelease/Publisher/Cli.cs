using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkshopPublisher;

internal static class Cli
{
    public const string Help = """
        VTOL VR Workshop Publisher
        WorkshopPublisher.exe                         Open the desktop publisher
        WorkshopPublisher.exe gui [--offline]         Inspect staged files without Steam
        WorkshopPublisher.exe status [--offline] [--json]
        WorkshopPublisher.exe compare                 Compare installed DLLs, staged releases and Git without syncing
        WorkshopPublisher.exe init                    Create missing workshop.json files in source projects
        WorkshopPublisher.exe stage [MOD ...]         Stage verified GitHub releases (default: ReleaseMods.json)
        WorkshopPublisher.exe stage --local [MOD ...] Build and stage from local sources instead
        WorkshopPublisher.exe notes MOD               Print staged version notes from ChangeNotes or its GitHub tag
        WorkshopPublisher.exe publish --changed       Sync changed packages and workshop.json for existing items
        WorkshopPublisher.exe publish MOD [MOD ...]   Explicit updates (including current DLLs)
        WorkshopPublisher.exe publish MOD --force-binary
                                                      Upload staged files and loader hash with any listing edits
        WorkshopPublisher.exe create MOD [MOD ...]    New private items; use saved descriptions, thumbnails and tags
        WorkshopPublisher.exe verify [MOD ...]        Check receipts or compare staged DLLs with Steam
        WorkshopPublisher.exe retry [MOD ...]         Only confirmed rejections, not uncertain submissions

        publish, create, retry: --dry-run (no submission), --allow-older (staged version below local),
          --yes (explicit noninteractive approval; otherwise type PUBLISH once after review).
        publish, create: --notes-dir DIR (MOD.txt for each selected item), or for one item:
          --notes-file FILE | --notes TEXT, --title TEXT, --description-file FILE,
          --preview JPG_OR_PNG, --tags "Weapon,Multiplayer Compatible,Host Enforced",
          --visibility Private|FriendsOnly|Unlisted|Public (updates only).
        Notes are always plain text. Each mod's workshop.json controls the listing, not the DLL.
        A listing-only update leaves the installed files alone. Explicit overrides apply once.
        Use the Steam Workshop page for Required Items. No Steam passwords or API keys needed.
        """;

    private static readonly string[] Switches = ["--offline", "--local", "--json", "--changed", "--yes", "--dry-run", "--allow-older", "--force-binary"];
    private static readonly string[] Edits = ["--notes", "--notes-file", "--notes-dir", "--title", "--description-file", "--preview", "--tags", "--visibility"];

    internal static async Task<int> RunAsync(Publisher publisher, string[] args)
    {
        var command = args[0];
        var names = new List<string>();
        var options = new Dictionary<string, string>();
        IEnumerable<string> allowed = command switch
        {
            "status" => new[] { "--offline", "--json" },
            "publish" => Edits.Concat(["--changed", "--yes", "--allow-older", "--dry-run", "--force-binary"]),
            "create" => Edits.Concat(["--yes", "--allow-older", "--dry-run"]),
            "retry" => ["--yes", "--allow-older", "--dry-run"],
            "stage" => ["--local"],
            "notes" or "verify" or "init" or "compare" => Array.Empty<string>(),
            _ => throw new ArgumentException("Unknown command. Use --help.")
        };
        for (int i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith('-')) { names.Add(Inventory.RequireName(arg)); continue; }
            if (!allowed.Contains(arg)) throw new ArgumentException($"Unsupported option for {command}: {arg}");
            string value = "";
            if (!Switches.Contains(arg))
            {
                if (++i >= args.Length || args[i].StartsWith("--")) throw new ArgumentException($"{arg} requires a value.");
                value = args[i];
            }
            if (!options.TryAdd(arg, value)) throw new ArgumentException("Duplicate option: " + arg);
        }
        bool Has(string key) => options.ContainsKey(key);
        string? Option(string key) => options.GetValueOrDefault(key);
        bool changed = Has("--changed"), dryRun = Has("--dry-run"), allowOlder = Has("--allow-older");
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            throw new ArgumentException("Name each mod only once.");
        if (command == "publish" && changed == (names.Count > 0)) throw new ArgumentException("Choose --changed or one or more mod names.");
        bool forceBinary = Has("--force-binary");
        if (forceBinary && names.Count != 1) throw new ArgumentException("--force-binary requires one explicit mod name, not --changed or a batch.");
        if (command == "create" && names.Count == 0) throw new ArgumentException("create requires at least one explicit mod name.");
        if (command == "notes" && names.Count != 1) throw new ArgumentException("notes requires one mod name.");
        if (command is "status" or "init" or "compare" && names.Count != 0) throw new ArgumentException($"{command} operates on all projects.");
        if (names.Count != 1 && Edits.Any(key => key != "--notes-dir" && Has(key)))
            throw new ArgumentException("Per-item edits require one explicit mod name. Use --notes-dir for batch notes.");
        if (new[] { "--notes", "--notes-dir", "--notes-file" }.Count(Has) > 1)
            throw new ArgumentException("Choose just one notes input.");
        if (command == "create" && Has("--visibility")) throw new ArgumentException("New mods are always private.");
        if (dryRun && Has("--yes")) throw new ArgumentException("Use --dry-run or --yes, not both.");

        if (command == "stage")
        {
            bool local = Has("--local");
            Console.WriteLine(local ? "Building and staging local sources…" : "Staging GitHub releases…");
            await publisher.StageAsync(names, local, Console.WriteLine);
            return 0;
        }
        if (command == "compare")
        {
            var review = await publisher.ReviewLocalSyncAsync();
            Console.WriteLine($"Local installation: {review.Mods}\nIdentical: {review.Matching} · Different: {review.Changes.Count}");
            foreach (var change in review.Changes)
                Console.WriteLine($"\n{change.Summary}\n{(change.Preselected ? "Eligible" : "Approval required")}\n{change.Details}");
            foreach (var reason in review.Skipped) Console.WriteLine("Skipped: " + reason);
            Console.WriteLine("Comparison only. No DLLs replaced.");
            return 0;
        }
        if (command == "verify") return PrintResults(await publisher.VerifyAsync(names));
        var catalog = await publisher.ScanAsync(command == "notes" || Has("--offline"), initialize: command == "init");
        if (command is "status" or "init")
        {
            Status(catalog, Has("--json"));
            return catalog.Packages.Any(p => p.State == State.Blocked) ? 2 : 0;
        }
        if (command == "notes")
        {
            var package = Publisher.Select(catalog, names[0]);
            if (package.Version == null) throw new InvalidOperationException(package.BlockReason);
            Console.WriteLine(await publisher.NotesAsync(package));
            return 0;
        }

        Console.WriteLine("Steam: " + catalog.Account);
        IReadOnlyList<Request> requests;
        if (command == "retry") requests = publisher.RetryRequests(catalog, names);
        else
        {
            if (changed && catalog.Packages.Any(p => p.State == State.Blocked))
                throw new InvalidOperationException("Blocked packages found. Run status and fix them or select eligible items by name.");
            if (changed)
                foreach (var p in catalog.Packages.Where(p => p.State == State.Unverified))
                    Console.WriteLine($"Skipped {p.Name}: missing or invalid Steam hash. Select explicitly to update.");
            var targets = changed ? catalog.Packages.Where(p => p.State == State.Changed) : Publisher.Choose(catalog, names);
            requests = await Task.WhenAll(targets.Select(async p =>
            {
                string? notesFile = Option("--notes-dir") is string dir ? Path.Combine(dir, p.Name + ".txt") : Option("--notes-file");
                string notes = Option("--notes") ?? (notesFile != null ? await File.ReadAllTextAsync(notesFile) : await publisher.NotesAsync(p, forceBinary));
                string? description = Option("--description-file") is string file ? await File.ReadAllTextAsync(file) : null;
                string[]? tags = Option("--tags")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                return new Request(p, notes, command == "create", Option("--title"), description, Option("--preview"), Option("--visibility"), tags,
                    ForceBinary: forceBinary);
            }));
        }
        if (requests.Count == 0)
        {
            Console.WriteLine(command == "retry" ? "No rejected uploads to retry." : "No changed existing listings. New mods require create.");
            return 0;
        }

        var plan = requests.Select(r => Publisher.Normalize(r, allowOlder || dryRun)).ToArray();
        await publisher.PublishAsync(plan, true, allowOlder || dryRun, Console.WriteLine);
        foreach (var r in plan)
        {
            Console.WriteLine("\n" + Publisher.Describe(r));
            if (r.Package.Warning != null) Console.WriteLine("WARNING: " + r.Package.Warning);
            if (r.Package.IsOlder && !r.ListingOnly) Console.WriteLine("Live submission requires --allow-older.");
            if (r.Description != null) Console.WriteLine("Listing description:\n" + r.Description);
            if (r.Preview != null) Console.WriteLine("Thumbnail: " + r.Preview);
            Console.WriteLine("Change notes:\n" + r.Notes);
        }
        if (dryRun)
        {
            Console.WriteLine($"\nDry run: {plan.Length} validated. No submissions made.");
            return 0;
        }
        if (!Has("--yes"))
        {
            if (Console.IsInputRedirected) throw new InvalidOperationException("No interactive terminal. Use --dry-run or explicitly pass --yes.");
            Console.Write($"\nType PUBLISH to submit {plan.Length} item(s) to Steam: ");
            if (Console.ReadLine() != "PUBLISH") { Console.WriteLine("Cancelled. No submissions made."); return 3; }
        }
        return PrintResults(await publisher.PublishAsync(plan, false, allowOlder, Console.WriteLine));
    }

    private static int PrintResults(IReadOnlyList<Receipt> receipts)
    {
        foreach (var result in receipts) Console.WriteLine($"{(result.Verified ? "OK" : "CHECK")} {result.Name}: {result.Message}");
        Console.WriteLine($"{receipts.Count(r => r.Verified)}/{receipts.Count} items verified.");
        return receipts.Any(r => !r.Verified) ? 2 : 0;
    }

    private static void Status(Catalog catalog, bool json)
    {
        if (json)
        {
            var settings = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                catalog.Account,
                Packages = catalog.Packages.Select(p => new { p.Name, p.State, p.Version, p.Installed, Id = p.Listing?.Id,
                    Visibility = p.Listing?.Visibility, p.Title, DesiredVisibility = p.Source?.Visibility, p.ContentState,
                    p.Changes, p.ListingChangeOnly, p.DescriptionPath, p.Preview, p.Tags, p.Warning, p.BlockReason, p.Sha256 }),
                Unmatched = catalog.Unmatched.Select(l => new { l.Id, l.Title })
            }, settings));
            return;
        }
        Console.WriteLine($"{catalog.Account}   /   VTOL VR Mod Loader\n");
        Console.WriteLine($"{"Package",-26} {"Staged",-12} {"Installed",-12} {"Status",-11} Workshop");
        foreach (var p in catalog.Packages)
        {
            Console.WriteLine($"{p.Name,-26} {p.Version?.ToString() ?? "-",-12} {p.Installed?.ToString() ?? "-",-12} {p.State,-11} {p.Listing?.Id} {p.Listing?.Visibility}");
            if (p.Warning != null) Console.WriteLine("  ! " + p.Warning);
            if (p.State == State.Blocked) Console.WriteLine("  ! " + p.BlockReason);
        }
        foreach (var l in catalog.Unmatched) Console.WriteLine($"Unmatched: #{l.Id} {l.Title}");
    }
}
