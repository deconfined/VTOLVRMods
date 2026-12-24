using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text.Json;
using WorkshopPublisher;

static void Expect(bool result, string message)
{
    if (!result) throw new Exception(message);
}

static void Reject(Action act, string contains)
{
    try { act(); }
    catch (Exception e) when (e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase)) { return; }
    throw new Exception("Expected rejection: " + contains);
}

string plain = ChangeNotes.Plain("[h2]Update[/h2]\n[list]\n[*] [b]New[/b] mode\n   [*] [code]TSD[/code] [RDR]\n[/list]");
Expect(plain == "Update\n\n- New mode\n- TSD [RDR]", "Steam list markup or lost label: " + plain);
string github = ChangeNotes.Plain("## v1.1.0\r\n\r\n* **Test** `AIM-260`\r\n   - _Added_ [link](https://example.org/)\n[/list]");
Expect(github == "v1.1.0\n\n- Test AIM-260\n- Added link (https://example.org/)", "Markdown or indents leaked: " + github);
string link = ChangeNotes.Plain("[URL=https://example.org/]Guide[/URL] [b]ok[/b] [RDR] <5 kt / __state");
Expect(link == "Guide (https://example.org/) ok [RDR] <5 kt / __state", "Damaged labels or URL: " + link);
Expect(ChangeNotes.Plain(github) == github, "Review must equal submitted text");
Expect(ChangeNotes.FromRelease("v1.0.1", "## v1.0.1 — Reloads\n\n- Fixed reloads.\n\n## What's Changed\n* Release v1.0.1 — Reloads by @user in https://github.com/u/foo/pull/2\n\n**Full Changelog**: https://github.com/u/foo/compare/a...b")
       == "v1.0.1 — Reloads\n\n- Fixed reloads.", "The generated release bullet should not repeat the heading");
Expect(ChangeNotes.FromRelease("v1.0.0", "## What's Changed\n* Fixed slot names by @user in https://github.com/u/foo/pull/1\n\n## New Contributors\n* @user made their first contribution in https://github.com/u/foo/pull/1")
       == "v1.0.0\n\n- Fixed slot names", "Generated release summaries must retain substantive PR titles");
Expect(ChangeNotes.FromRelease("v2.0.0", "v2.0.0\n\nFull Changelog: https://github.com/u/foo/commits/v2.0.0") == "v2.0.0", "Link-only releases should use the staged tag fallback");
string ReleaseBody(string tag, bool draft = false, bool prerelease = false) =>
    JsonSerializer.Serialize(new { tag_name = tag, body = "[b]Fixed[/b] the radar.", draft, prerelease });
Expect(ReleaseSource.ReleaseNotes("Test", "v1.0.0", ReleaseBody("Test/v1.0.0")) == "v1.0.0\n\nFixed the radar.",
    "A matching mod release should provide plain notes");
foreach (string release in new[] { ReleaseBody("Other/v1.0.0"), ReleaseBody("Test/v1.0.1"), ReleaseBody("v1.0.0"),
    ReleaseBody("Test/v1.0.0", draft: true), ReleaseBody("Test/v1.0.0", prerelease: true) })
    Expect(ReleaseSource.ReleaseNotes("Test", "v1.0.0", release) == "v1.0.0", "Wrong GitHub release accepted for this staged version");
Console.WriteLine("Passed: flat Steam notes; links, version lines and cockpit labels retained");

var sandbox = Directory.CreateTempSubdirectory("WorkshopPublisherChecks-");
try
{
    ManagedComparisonChecks.Run(sandbox.FullName);
    SourceEvidenceChecks.Run(sandbox.FullName);
    Console.WriteLine("Passed: managed IL, field data, resources, build stamps, Git history and working tree changes");
    SymbolSyncChecks.Run(sandbox.FullName);

    const string name = "PublisherChecks";
    var root = Directory.CreateDirectory(Path.Combine(sandbox.FullName, "WorkshopRelease")).FullName;
    var source = Directory.CreateDirectory(Path.Combine(sandbox.FullName, name)).FullName;
    var project = Path.Combine(source, name + ".csproj");
    File.WriteAllText(project, "<Project />");
    var sourceItem = Path.Combine(source, "item.json");
    var file = Path.Combine(source, "workshop.json");
    var image = Path.Combine(source, "thumbnail.png");
    var game = Directory.CreateDirectory(Path.Combine(sandbox.FullName, "Game")).FullName;
    var package = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
    string dll = Path.Combine(package, name + ".dll");
    File.Copy(Assembly.GetExecutingAssembly().Location, dll);
    var json = Path.Combine(package, "item.json");
    File.WriteAllText(json, """{"Title":"Test mod","Description":"[b]Test[/b]","MetaData":{"DllName":"PublisherChecks.dll","DllHash":"","ShowOnMainList":true,"AllowLoadOnStart":true}}""");
    File.WriteAllText(Path.Combine(root,"ReleaseMods.json"), "[\"PublisherChecks\"]");
    File.Copy(json, sourceItem);
    using var publisher = new Publisher(root, game, sandbox.FullName);
    Reject(() => Cli.RunAsync(publisher, ["stage", "--local", name]).GetAwaiter().GetResult(), "Unsupported option");
    var local = Inventory.Read(package, name);
    var md5 = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(dll)));
    Expect(JsonDocument.Parse(local.Metadata).RootElement.GetProperty("DllHash").GetString() == md5, "Steam DLL hash did not match package bytes");
    var item = new Listing(10, "Custom name", "[h1]Workshop copy[/h1]", "Unlisted", ["Vehicle", "Host Enforced"], local.Metadata, DateTime.UtcNow);
    var outdated = item with { Metadata = item.Metadata.Replace(md5,new string('0',32)).Replace("{","{\"Extra\":true,") };
    Catalog Scan(params Listing[] items) => Inventory.Scan(root, game, [name], "owner", items);
    Package Match(params Listing[] items) => Publisher.Select(Scan(items), name);
    var fresh = Match(item);
    var change = Match(outdated);
    Expect(fresh.State == State.Current && change.State == State.Changed && change.Metadata.Contains("\"Extra\":true"), "DLL match or forward metadata compatibility failed");
    var unknown = Match(item with { Metadata=item.Metadata.Replace(md5, "") });
    Expect(unknown.State == State.Unverified && unknown.CanUpdate, "An absent legacy hash is not proof of a changed DLL");
    Expect(Match(item with {Metadata=item.Metadata.Replace(md5, new string('!',32))}).State == State.Unverified, "Invalid hashes must require explicit selection");
    Expect(Match(item with {Metadata=item.Metadata.Replace("true","false")}).State == State.Changed, "Loader flags changed without DLL change");
    Expect(Match(item, item with { Id = 20 }).State == State.Blocked, "Ambiguous targets must never be published");
    Expect(Match(item with {Title = local.Title, Metadata="malformed"}).State == State.Blocked, "Must not guess identity from title");
    var pinned = Directory.CreateDirectory(Path.Combine(sandbox.FullName, "F16RealismMod")).FullName;
    File.WriteAllText(Path.Combine(pinned, "F16RealismMod.csproj"), "<Project />");
    File.WriteAllText(Path.Combine(pinned, "item.json"), File.ReadAllText(json).Replace(name, "F16RealismMod"));
    Expect(Inventory.Scan(root, game, ["F16RealismMod"], "owner", []).Packages.Single().BlockReason!.Contains("3854415833"),
        "Absent pinned item must not become a new listing");
    Expect(Scan(item).Packages.Single().Name == name, "Only ReleaseMods projects should enter the queue");
    foreach (var entry in new[] { "private-key.txt", "workshop.json", "thumbnail.png", "thumbnail.jpg" })
    {
        string extra = Path.Combine(package, entry);
        File.WriteAllText(extra, "not for publishing");
        Expect(Match(item).State == State.Blocked, "Additional files must block upload: " + entry);
        File.Delete(extra);
    }
    File.Delete(project);
    var missing = WorkshopMetadata.Initialize(root, Match(item));
    Expect(missing.State == State.Blocked && !File.Exists(file), "Missing project must not become a metadata destination");
    File.WriteAllText(project, "<Project />");
    Reject(() => Inventory.RequireName("..\\not-a-mod"), "Invalid mod");
    Console.WriteLine("Passed: identity, changed DLLs and metadata, invalid targets and upload folder boundaries");

    var plan = Publisher.Normalize(new Request(change, "[i]Notes[/i]"), false);
    Expect(plan is { Description:null, Preview:null, Tags:null, Visibility:null, Title:null, Notes:"Notes" }, "A default update must not mutate the listing");
    var live = item with { Updated = item.Updated.AddSeconds(5), Metadata=change.Metadata };
    Expect(Publisher.Confirmed(plan, live), "Correct readback was rejected");
    Expect(!Publisher.Confirmed(plan, live with {Title="Replaced"}) && !Publisher.Confirmed(plan, outdated)
        && !Publisher.Confirmed(plan, live with {Visibility="Public"}) && !Publisher.Confirmed(plan, live with {Id=91}), "Incorrect readback accepted");
    var older = plan with { Package=change with {Installed=new Version(99,0,0,0)} };
    Reject(() => Publisher.Normalize(older, false), "older");
    Expect(Publisher.Normalize(older, true).Package.IsOlder, "Explicit development override");
    Reject(() => Publisher.Normalize(plan with {Create=true}, false), "Already on Steam");
    Reject(() => Publisher.Normalize(plan with {Description=new string('ñ', 4100)}, false), "UTF-8");
    Reject(() => Publisher.Normalize(plan with {Tags=["Client Side","Host Enforced"]}, false), "either");
    var create = new Request(Match(),"Initial release",true,Tags:["Weapon"]);
    Reject(() => Publisher.Normalize(create with {Visibility="Public"}, false), "private");
    Reject(() => Publisher.Normalize(create, false), "thumbnail");
    string preview = Path.Combine(sandbox.FullName, "preview.png");
    File.WriteAllBytes(preview, new byte[1 << 20]);
    Reject(() => Publisher.Normalize(create with {Preview=preview}, false), "1 MiB");
    File.WriteAllBytes(preview, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
    create = Publisher.Normalize(create with {Preview=preview},false);
    Expect(create is { Visibility:"Private", Description:"[b]Test[/b]" }, "Description markup must survive private creation");
    Console.WriteLine("Passed: field preservation, rollback guard, byte limits, private creation and readback checks");

    var notesDir = Directory.CreateDirectory(Path.Combine(source, "ChangeNotes")).FullName;
    var label = Inventory.VersionLabel(local.Version!);
    File.WriteAllText(Path.Combine(notesDir, label + ".txt"), $"{label}\r\n\r\n[*] [b]Staged version[/b]");
    File.WriteAllText(Path.Combine(notesDir, "v99.99.99.txt"), "Newer unreleased notes");
    Expect(await publisher.NotesAsync(change) == $"{label}\n\n- Staged version",
        "Notes should come from the source file for exactly the staged version, in plain text");
    Expect(await publisher.NotesAsync(change with { Version = new Version(1, 2, 3, 4) }) == "v1.2.3.4",
        "A non-release revision must not use notes for a different build");

    // Existing pages seed from Steam, even before the first package is staged.
    var parked = Path.Combine(sandbox.FullName, "Parked");
    Directory.Move(package, parked);
    File.Copy(preview, image);
    var seeded = WorkshopMetadata.Initialize(root, Match(item));
    var seed = JsonSerializer.Deserialize<WorkshopMetadata>(File.ReadAllText(file))!;
    Expect(seeded is { State: State.Unstaged, Preview: null } && seed.Title == item.Title && seed.Description == item.Description &&
        seed.WorkshopId == item.Id && seed.Visibility == item.Visibility && seed.Tags.SequenceEqual(item.Tags),
        "Initialization must preserve the owned listing rather than replace it with manifest text or a different thumbnail");
    Expect(!Directory.Exists(package), "Initializing the source listing must not create a staged folder");
    File.Delete(file);
    Directory.Move(parked, package);

    // New listings use the source manifest and artwork, not the staged item.json.
    string copy = "[h1]Saved listing[/h1]\n\n[list]\n[*]Custom copy — local\n[/list]";
    File.WriteAllText(sourceItem, JsonSerializer.Serialize(new
    {
        Title = "Local name", Description = copy, Tags = new[] { "Weapon", "Multiplayer Compatible", "Host Enforced" },
        MetaData = new { DllName = name + ".dll", AllowLoadOnStart = true, ShowOnMainList = true }
    }));
    var preset = WorkshopMetadata.Initialize(root, Match());
    Expect(preset is { Title: "Local name", Source.Visibility: "Private" } && preset.DescriptionPath == file &&
        !File.Exists(Path.Combine(package, "workshop.json")) && !File.Exists(Path.Combine(package, "thumbnail.png")),
        "Initialization didn't isolate source files from the staged release");
    var auto = Publisher.Normalize(new Request(preset, "[b]Plain notes[/b]", true), false);
    Expect(auto.Preview == image && auto.Description == copy && auto.Notes == "Plain notes" &&
           auto.Visibility == "Private" && auto.Tags!.SequenceEqual(["Weapon","Multiplayer Compatible","Host Enforced"]),
           "A saved listing should be ready without providing any field overrides");
    Expect(preset.Fingerprint == local.Fingerprint, "Listing files must stay outside the staged payload");
    var draft = new ProjectRow(preset, false, () => { }, null) { Notes = "[b]Plain notes[/b]", Included = true };
    var gui = Publisher.Normalize(draft.BuildRequest(), false);
    Expect(draft.Included && gui.Create && gui.Preview == auto.Preview && gui.Description == auto.Description &&
           gui.Tags!.SequenceEqual(auto.Tags!) && gui.Notes == auto.Notes, "Desktop and CLI must agree on the new listing");
    var initial = JsonSerializer.Deserialize<WorkshopMetadata>(File.ReadAllText(file))!;
    (initial with { Description = "Revised listing" }).Save(root, preset);
    draft.Description = "Superseded draft";
    var refreshed = new ProjectRow(WorkshopMetadata.Initialize(root, Match()), false, () => { }, draft);
    Expect(refreshed.Description == "Revised listing" && refreshed.Notes == draft.Notes, "Refresh ignored changed local copy or discarded edited notes");
    refreshed.Description = "Manual edit";
    refreshed.SetPreview(preview);
    var custom = new ProjectRow(Match(), false, () => { }, refreshed).BuildRequest();
    Expect(custom.Description == "Manual edit" && custom.Preview == preview, "Refresh discarded a manual override");
    var manual = Publisher.Normalize(new Request(preset, "Test", true, Description:"Override", Preview:preview, Tags:["Helmet"]),false);
    Expect(manual.Description == "Override" && manual.Preview == preview && manual.Tags!.SequenceEqual(["Helmet"]), "Explicit values did not win");
    File.AppendAllText(image, "different bytes");
    Reject(() => Publisher.Normalize(auto, false), "thumbnail changed");
    Reject(() => refreshed.SaveMetadata(root), "thumbnail changed on disk");
    File.Delete(file);
    Console.WriteLine("Passed: exact version notes, Steam-first initialization, source manifest, refresh, overrides and stale preview protection");

    var settings = seed with { Description = "[b]One[/b]\nTwo", Thumbnail = "thumbnail.png" };
    foreach (var invalid in new[] { preview, "../Other/thumbnail.png", "sub/thumbnail.png", "./thumbnail.png", "other.png", "thumbnail.jpeg" })
    {
        var bad = settings with { Thumbnail = invalid };
        Reject(() => bad.Save(root, local), "thumbnail.jpg or thumbnail.png");
        File.WriteAllText(file, JsonSerializer.Serialize(bad));
        Expect(Match(item).State == State.Blocked, "Escaping or nonstandard thumbnail path accepted: " + invalid);
        File.Delete(file);
    }
    File.Copy(preview, image, true);
    settings.Save(root, local);
    var saved = item with { Description = "[b]One[/b]\r\nTwo", Tags = ["host enforced", "vehicle"],
        PreviewUrl = $"https://images.steamusercontent.com/ugc/123/{WorkshopMetadata.PreviewId(image).ToLowerInvariant()}/?size=512" };
    var synced = Match(saved);
    Expect(synced is { State:State.Current, Changes:ListingFields.None } && synced.Fingerprint == local.Fingerprint &&
        synced.DescriptionPath == file && synced.Preview == image, "Line endings, tag order/case or thumbnail URL produced a false change");
    Expect(Match().State == State.Blocked && Match(saved with {Id=999}).State == State.Blocked, "A pinned item was retargeted or offered for creation");
    var unchanged = new ProjectRow(synced, false, () => {}, null) { Notes = "Reupload" };
    Expect(unchanged.HasPreview && unchanged.BuildRequest() is { Title:null, Description:null, Tags:null, Visibility:null, Preview:null },
        "Inspecting a matched thumbnail should not resubmit it");
    var mods = new (Listing Other, ListingFields Field)[]
    {
        (saved with {Title = "Steam edit"}, ListingFields.Title),
        (saved with {Description = "Old description"}, ListingFields.Description),
        (saved with {Tags = ["Sound"]}, ListingFields.Tags),
        (saved with {Visibility = "Private"}, ListingFields.Visibility),
        (saved with {PreviewUrl = null}, ListingFields.Thumbnail)
    };
    foreach (var (other, field) in mods)
    {
        var changed = Match(other);
        Expect(changed.State == State.Changed && changed.Changes == field && changed.ListingChangeOnly, $"Undetected {field} drift");
        string note = await publisher.NotesAsync(changed);
        Expect(note.Contains(field.ToString(), StringComparison.OrdinalIgnoreCase) && !note.Contains("v1."), "Reused release notes for a listing-only edit");
        var command = Publisher.Normalize(new Request(changed, note), false);
        var row = new ProjectRow(changed, false, () => {}, null) { Notes = note };
        var desktop = Publisher.Normalize(row.BuildRequest(), false);
        Expect(command.ListingOnly && desktop.ListingOnly && Publisher.Describe(command) == Publisher.Describe(desktop) &&
            command.Description == desktop.Description && Publisher.Confirmed(command, saved) && Publisher.Confirmed(desktop, saved) &&
            !Publisher.Confirmed(command, other) && !Publisher.Confirmed(command, saved with { Metadata = outdated.Metadata }),
            $"Wrong GUI/CLI delta or unreliable readback for {field}");
        Expect((command.Description != null) == (field == ListingFields.Description) && (command.Preview != null) == (field == ListingFields.Thumbnail) &&
            (command.Tags != null) == (field == ListingFields.Tags) && (command.Title != null) == (field == ListingFields.Title) &&
            (command.Visibility != null) == (field == ListingFields.Visibility), $"Unrelated fields sent for {field}");
        var snapshot = Path.Combine(sandbox.FullName, "only-" + field);
        publisher.PrepareUpload(command, snapshot);
        Expect(!Directory.Exists(snapshot) && File.Exists(snapshot + ".png") == (field == ListingFields.Thumbnail),
            "Listing-only request staged downloadable files or the wrong artwork");
    }
    var legacy = Match(saved with { Metadata = unknown.Listing!.Metadata, Title = "Different" });
    var legacyChange = Publisher.Normalize(new Request(legacy with { Installed = new Version(99,0) }, "Title fix"), false);
    Expect(legacy.State == State.Changed && legacyChange.ListingOnly &&
        Publisher.Confirmed(legacyChange, saved with { Metadata=unknown.Listing.Metadata }),
        "A listing edit should never publish unverified or older binaries");
    // A missing loader hash plus a tag change used to permit only a page edit.
    var noHash = saved with { Metadata = saved.Metadata.Replace($"\"{md5}\"", "null"), Tags = ["Vehicle", "Weapon", "Host Enforced"] };
    var repair = Match(noHash);
    var repairRow = new ProjectRow(repair, false, () => {}, null);
    await repairRow.LoadNotesAsync(publisher);
    var listingNote = repairRow.Notes;
    var safeEdit = Publisher.Normalize(repairRow.BuildRequest(), false);
    Expect(repair.ContentState == State.Unverified && safeEdit.ListingOnly && !safeEdit.ForceBinary &&
        safeEdit.Tags!.SequenceEqual(settings.Tags) && listingNote.Contains("tags"), "Automatic selection must not replace an unverified DLL");
    repairRow.ForceBinary = true;
    await repairRow.LoadNotesAsync(publisher);
    var forced = Publisher.Normalize(repairRow.BuildRequest(), false);
    var forcedCli = Publisher.Normalize(new Request(repair, await publisher.NotesAsync(repair, true), ForceBinary: true), false);
    Expect(repairRow.Included && forced.ForceBinary && !forced.ListingOnly && forced.Notes == $"{label}\n\n- Staged version" &&
        forced.Notes == forcedCli.Notes && Publisher.Describe(forced) == Publisher.Describe(forcedCli) &&
        Publisher.Describe(forced).Contains(md5) && forced.Tags!.SequenceEqual(settings.Tags) && forced.Description == null &&
        forced.Title == null && forced.Preview == null && forced.Visibility == null,
        "The full release, only the pending tag changes, and release notes must be reviewed together");
    var reviewed = Publisher.Normalize(forced, false);
    var repaired = saved with { Updated = saved.Updated.AddSeconds(5) };
    Expect(!reviewed.ListingOnly && Publisher.Confirmed(reviewed, repaired) &&
        !Publisher.Confirmed(reviewed, repaired with { Metadata = noHash.Metadata }) &&
        !Publisher.Confirmed(reviewed, repaired with { Tags = noHash.Tags }),
        "Readback must require both a repaired DLL hash and the requested tags");
    var forcedPayload = Path.Combine(sandbox.FullName, "repair");
    publisher.PrepareUpload(reviewed, forcedPayload);
    Expect(Inventory.Read(forcedPayload, name).Fingerprint == repair.Fingerprint, "Forced update omitted or changed the staged package");
    Reject(() => Publisher.Normalize(reviewed with { Package = repair with { Installed = new Version(99, 0) } }, false), "older");
    Reject(() => Publisher.Normalize(create with { ForceBinary = true }, false), "existing Workshop items");
    Reject(() => Publisher.Normalize(reviewed with { Package = Match(noHash, noHash with { Id = 11 }) }, false), "Multiple listings");
    var currentForced = Publisher.Normalize(new Request(synced, "Refresh", Tags: ["Weapon"], ForceBinary: true), false);
    Expect(!currentForced.ListingOnly && currentForced.Tags!.Single() == "Weapon", "A current hash prevented explicit full replacement");
    repairRow.ForceBinary = false;
    Expect(!repairRow.Included && repairRow.Notes == listingNote && Publisher.Normalize(repairRow.BuildRequest(), false).ListingOnly,
        "Turning off a forced update did not restore the default scope and note");
    repairRow.Included = true;
    repairRow.Notes = "Pilot's edit";
    repairRow.ForceBinary = true;
    var freshRow = new ProjectRow(repair, false, () => {}, repairRow);
    Expect(repairRow.Notes == "Pilot's edit" && !freshRow.ForceBinary && !freshRow.Included && freshRow.Notes == repairRow.Notes,
        "A forced selection survived a refresh or lost manual notes");
    repairRow.Included = false;
    Expect(!repairRow.ForceBinary && !repairRow.Included && repairRow.Notes == "Pilot's edit", "Clearing selection retained a forced upload");
    Console.WriteLine("Passed: explicit DLL hash repair with listing edits, notes, payload, approvals and readback");
    var combined = Match(saved with { Metadata = outdated.Metadata, Title = "Old title", Description = "Old text" });
    var combinedEdit = Publisher.Normalize(new Request(combined, "New build", Title:"Override"), false);
    Expect(!combinedEdit.ListingOnly && combinedEdit.Title == "Override" && combinedEdit.Description == settings.Description &&
        combinedEdit.Tags == null && combinedEdit.Preview == null, "Combined content and listing delta or explicit override lost");
    string payload = Path.Combine(sandbox.FullName,"Upload");
    publisher.PrepareUpload(combinedEdit, payload);
    Expect(Directory.GetFiles(payload).Select(Path.GetFileName).Order().SequenceEqual(["item.json",name + ".dll"]) &&
        !File.Exists(Path.Combine(payload, "workshop.json")), "workshop.json leaked into Steam content");
    unchanged.Title = "Saved by pilot";
    unchanged.SaveMetadata(root);
    var edited = Match(saved);
    Expect(edited is { Title:"Saved by pilot", State:State.Changed, Changes:ListingFields.Title } && !edited.SameRevision(synced) &&
        edited.Fingerprint == synced.Fingerprint, "Desktop save didn't register as a separate listing revision");
    var reconciled = Match(saved with { Title = edited.Title });
    Expect(reconciled.State == State.Current && reconciled.Changes == ListingFields.None, "A successful listing sync queued a duplicate upload");
    Reject(() => unchanged.SaveMetadata(root), "changed on disk");
    var updated = new ProjectRow(edited, false, () => {}, unchanged);
    updated.Description = "Edited after refresh";
    updated.SetPreview(preview);
    updated.SaveMetadata(root);
    var imported = Match(saved);
    Expect(imported.Description == updated.Description && imported.Preview == image && imported.Changes == (ListingFields.Title | ListingFields.Description),
        "Moving an identical image changed the listing, or an external preview was not imported");
    var wrongFormat = Path.Combine(sandbox.FullName, "mislabeled.jpg");
    File.Copy(preview, wrongFormat);
    var invalidImport = new ProjectRow(imported, false, () => {}, null) { Title = "Do not save" };
    invalidImport.SetPreview(wrongFormat);
    Reject(() => invalidImport.SaveMetadata(root), "format must match");
    Expect(imported.SameRevision(Match(saved)) && !File.Exists(Path.Combine(source, "thumbnail.jpg")),
        "A failed image import must not alter the listing or artwork");
    var replacement = Path.Combine(sandbox.FullName, "Replacement.PNG");
    File.Copy(preview, replacement);
    File.AppendAllText(replacement, "same path, different bytes");
    var replacing = new ProjectRow(imported, false, () => {}, updated);
    replacing.SetPreview(replacement);
    replacing.SaveMetadata(root);
    var replaced = Match(saved);
    Expect(replaced.Preview == image && Inventory.Hash(image) == Inventory.Hash(replacement) &&
        replaced.Changes.HasFlag(ListingFields.Thumbnail) && !imported.SameRevision(replaced) &&
        replaced.Fingerprint == imported.Fingerprint && !File.Exists(Path.Combine(package, "thumbnail.png")),
        "In-place thumbnail import was missed or changed the staged payload");
    File.Delete(image);
    Expect(Match(saved).State == State.Blocked, "Missing declared thumbnail was silently ignored");
    File.WriteAllText(file, """{"Title":"Missing required fields"}""");
    Expect(Match(saved).State == State.Blocked, "Incomplete file silently fell back to a stale template");
    File.WriteAllText(file, "{");
    Expect(Match(saved).State == State.Blocked, "Malformed listing should be blocked");
    File.Delete(file);
    (settings with { WorkshopId = null, Visibility = "Private" }).Save(root, local, preview);
    var privateDraft = Publisher.Normalize(new Request(Match(), "Private", true), false);
    Expect(privateDraft.Create && privateDraft.Visibility == "Private" && privateDraft.Description == settings.Description &&
        privateDraft.Preview == image && privateDraft.Tags!.SequenceEqual(item.Tags) && Inventory.Hash(image) == Inventory.Hash(preview),
        "Private creation ignored workshop.json or its imported source thumbnail");
    File.Delete(file);
    Console.WriteLine("Passed: per-mod metadata, per-field drift, one-shot sync, content isolation, identity, review guards and verified image identity");

    // Exercise real package fingerprints, including symbol presence. A matching DLL alone
    // cannot authorize a different manifest or a locally generated PDB on Steam.
    var symbols = Path.Combine(package, name + ".pdb");
    var releaseFiles = new Dictionary<string, string?>
    {
        [name + ".dll"] = "sha256:" + local.Sha256.ToLowerInvariant(),
        ["item.json"] = "sha256:" + Inventory.Hash(json).ToLowerInvariant()
    };
    string PublishedPackage() => JsonSerializer.Serialize(new
    {
        tag_name = $"{name}/{label}", draft = false, prerelease = false,
        assets = releaseFiles.Select(pair => new { name = pair.Key, digest = pair.Value })
    });
    var published = new GitHubReleases(PublishedPackage());
    var noReleases = new GitHubReleases("");
    noReleases.VerifyUploads([safeEdit, legacyChange]);
    foreach (var upload in new[] { plan, forced, combinedEdit, privateDraft })
    {
        Reject(() => noReleases.VerifyUploads([legacyChange, upload]), "Stage from GitHub");
        published.VerifyUploads([legacyChange, upload]);
    }
    Reject(() => new GitHubReleases(PublishedPackage() + "\n" + PublishedPackage()), "Ambiguous GitHub asset");
    File.AppendAllText(dll, "same version, unpublished DLL");
    var untrusted = Inventory.Read(package, name);
    Expect(untrusted.Version == local.Version && untrusted.Sha256 != local.Sha256, "Invalid rebuild fixture");
    Reject(() => published.VerifyUploads([plan, forced with { Package = untrusted }]), "staged DLL");
    Reject(() => published.VerifyUploads([privateDraft with { Package = untrusted }]), "staged DLL");
    File.Copy(Assembly.GetExecutingAssembly().Location, dll, true);
    var originalManifest = File.ReadAllBytes(json);
    File.AppendAllText(json, "\n");
    Reject(() => published.VerifyUploads([plan with { Package = Inventory.Read(package, name) }]), "item.json");
    Reject(() => publisher.PrepareUpload(plan, Path.Combine(sandbox.FullName, "stale")), "changed during preparation");
    File.WriteAllBytes(json, originalManifest);
    File.WriteAllText(symbols, "release symbols");
    var withSymbols = plan with { Package = Inventory.Read(package, name) };
    Reject(() => published.VerifyUploads([withSymbols]), "PDB");
    releaseFiles[name + ".pdb"] = null;
    Reject(() => new GitHubReleases(PublishedPackage()).VerifyUploads([plan]), "PDB");
    releaseFiles[name + ".pdb"] = "sha256:" + Inventory.Hash(symbols);
    var symbolRelease = new GitHubReleases(PublishedPackage());
    symbolRelease.VerifyUploads([withSymbols]);
    Reject(() => symbolRelease.VerifyUploads([plan]), "PDB");
    File.AppendAllText(symbols, "development symbols");
    Reject(() => symbolRelease.VerifyUploads([plan with { Package = Inventory.Read(package, name) }]), "PDB");
    File.Delete(symbols);
    Console.WriteLine("Passed: GitHub-only package verification, mixed batches, forced updates, private creation and listing-only edits");

    // Real managed DLLs in isolated local and staged folders. Never use the game's Mods path.
    static void WriteDll(string path, string assemblyName, int major)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(assemblyName) { Version = new Version(major, 0, 0, 0) },
            typeof(object).Assembly);
        builder.DefineDynamicModule(assemblyName);
        builder.Save(path);
    }

    string Installed(string mod) => Path.Combine(game, mod, mod + ".dll");
    string Staged(string mod) => Path.Combine(root, mod, mod + ".dll");
    string[] syncNames = [name, "Upgrade", "Newer", "Identical", "NotInstalled", "LocalOnly"];
    foreach (var mod in syncNames.Skip(1))
    {
        var projectDir = Directory.CreateDirectory(Path.Combine(sandbox.FullName, mod)).FullName;
        File.WriteAllText(Path.Combine(projectDir, mod + ".csproj"), "<Project />");
        if (mod != "LocalOnly")
        {
            Directory.CreateDirectory(Path.Combine(root, mod));
            WriteDll(Staged(mod), mod, 2);
            File.WriteAllText(Path.Combine(root, mod, "item.json"), File.ReadAllText(json).Replace(name, mod));
        }
        File.WriteAllText(Path.Combine(projectDir, "item.json"), File.ReadAllText(json).Replace(name, mod));
        if (mod == "NotInstalled") continue;
        Directory.CreateDirectory(Path.Combine(game, mod));
        if (mod == "Identical") File.Copy(Staged(mod), Installed(mod));
        else WriteDll(Installed(mod), mod, mod == "Newer" ? 3 : 1);
    }
    var localFolder = Directory.CreateDirectory(Path.Combine(game, name)).FullName;
    File.Copy(dll, Installed(name));
    File.AppendAllText(Installed(name), "local development build");
    var localSettings = Path.Combine(Directory.CreateDirectory(Path.Combine(localFolder, "settings")).FullName, "pilot.ini");
    string[] keep = [localSettings, Path.Combine(localFolder, "item.json"), Path.Combine(localFolder, name + ".pdb"),
        Path.Combine(localFolder, "other.dll")];
    foreach (var path in keep) File.WriteAllText(path, "local:" + Path.GetFileName(path));

    IReadOnlyList<Package> LocalCatalog() => Inventory.Scan(root, game, syncNames, "Offline", null).Packages;
    var beforeSync = LocalCatalog();
    string Asset(Package p, string? tag = null, bool draft = false, bool prerelease = false, string? otherFile = null) =>
        JsonSerializer.Serialize(new { tag_name = tag ?? $"{p.Name}/{Inventory.VersionLabel(p.Version!)}", draft, prerelease,
            assets = new[] { new { name = otherFile ?? p.Name + ".dll", digest = "sha256:" + p.Sha256.ToLowerInvariant() } } });
    var releaseLines = string.Join("\n", beforeSync.Where(p => p.Version != null).Select(p => Asset(p)));
    var releaseInfo = new GitHubReleases(releaseLines);
    var backups = publisher.Backups;
    var review = LocalSync.Review(root, backups, beforeSync, releaseInfo);
    Expect(review.Changes.Select(c => c.Name).SequenceEqual([name, "Upgrade", "Newer"]) && review.Matching == 1 &&
        review.Changes.Single(c => c.Downgrade).Name == "Newer" && new ProjectRow(beforeSync[0], true, () => {}, null).Mismatch,
        "Review must find equal-version hash differences, upgrades and downgrades without adding absent or unstaged mods");
    foreach (var evidence in new[] { "", Asset(beforeSync[0], tag: "Other/v1.0.0"), Asset(beforeSync[0], tag: name + "/v9.0.0"),
        Asset(beforeSync[0], draft: true), Asset(beforeSync[0], prerelease: true), Asset(beforeSync[0], otherFile: "Other.dll"),
        Asset(beforeSync[0] with { Sha256 = new string('0', 64) }) })
    {
        var unverified = new GitHubReleases(evidence);
        Reject(() => unverified.VerifyUploads([forced]), "staged DLL");
        var unavailable = LocalSync.Review(root, backups, beforeSync, unverified);
        Expect(unavailable.Changes.Count == 0 && unavailable.Matching == 0 && unavailable.Skipped.Any(s => s.Contains("not verified")),
            "Unverified, unpublished or wrong-version DLL offered for sync");
        Reject(() => unavailable.Apply([name], true), "verified local");
    }

    // A higher version alone is not evidence that an installed development DLL is safe to replace.
    var sameVersion = review.Changes.Single(c => c.Name == name);
    var reviewedSource = new SourceEvidence(true, false, "Clean", "");
    var comparable = sameVersion with { Git = reviewedSource, Code = sameVersion.Code! with { Equivalent = true, InstalledDirty = false } };
    var upgrade = review.Changes.Single(c => c.Name == "Upgrade") with { Git = reviewedSource,
        Code = comparable.Code! with { Equivalent = false } };
    Expect(comparable.Preselected && !upgrade.Preselected && (upgrade with { InstalledRelease = true }).Preselected,
        "A verified upgrade must be distinguished from an unverified older development DLL");
    Expect(!(comparable with { Git = reviewedSource with { Unreleased = true } }).Preselected &&
           !(comparable with { Git = reviewedSource with { Known = false } }).Preselected &&
           !(comparable with { Code = comparable.Code! with { Equivalent = false } }).Preselected &&
           !(comparable with { Code = comparable.Code! with { Equivalent = null } }).Preselected &&
           !(comparable with { Code = comparable.Code! with { InstalledDirty = true } }).Preselected &&
           !(comparable with { Restoring = true }).Preselected &&
           !(comparable with { Installed = new Version(99, 0, 0, 0) }).Preselected,
        "Changed, unknown, unreleased, restore or downgrade candidates must require review");
    Expect(review.Changes.All(c => !c.Preselected), "A checkout without Git history cannot imply safety");
    Reject(() => review.Apply([name], false), "explicitly approve");
    Expect(!Directory.Exists(backups.Root), "A preview or unapproved sync created backups");

    var oldLocal = Inventory.Hash(Installed(name));
    var newerLocal = Inventory.Hash(Installed("Newer"));
    Reject(() => review.Apply([name, "Newer"], false), "downgrade approval");
    Expect(Inventory.Hash(Installed("Newer")) == newerLocal && Inventory.Hash(Installed(name)) == oldLocal,
        "An unapproved downgrade changed local files");
    var cleanUpgrade = File.ReadAllBytes(Staged("Upgrade"));
    File.AppendAllText(Staged("Upgrade"), "changed after review");
    Reject(() => review.Apply([name, "Upgrade"], true), "staged DLL changed");
    Expect(Inventory.Hash(Installed(name)) == oldLocal, "A changed staged file allowed a partial sync");
    File.WriteAllBytes(Staged("Upgrade"), cleanUpgrade);

    var originalUpgrade = File.ReadAllBytes(Installed("Upgrade"));
    File.AppendAllText(Installed("Upgrade"), "new local edits after review");
    var editedUpgrade = Inventory.Hash(Installed("Upgrade"));
    Reject(() => review.Apply([name, "Upgrade"], true), "installed DLL changed");
    Expect(Inventory.Hash(Installed(name)) == oldLocal && Inventory.Hash(Installed("Upgrade")) == editedUpgrade,
        "A stale local DLL was overwritten or an earlier replacement wasn't rolled back");

    var unsafeStore = new LocalBackups(Path.Combine(game, "bad-backups"), game);
    var unsavable = LocalSync.Review(root, unsafeStore, LocalCatalog(), releaseInfo);
    Reject(() => unsavable.Apply([name], true), "outside the Mods folder");
    Expect(Inventory.Hash(Installed(name)) == oldLocal, "Allowed a sync without safe backups");
    var retry = LocalSync.Review(root, backups, LocalCatalog(), releaseInfo);
    using (File.Open(Installed("Upgrade"), FileMode.Open, FileAccess.Read, FileShare.Read))
        Reject(() => retry.Apply([name, "Upgrade"], true), "Could not replace Upgrade.dll");
    Expect(Inventory.Hash(Installed(name)) == oldLocal && Inventory.Hash(Installed("Upgrade")) == editedUpgrade,
        "A locked DLL left a partial installation");
    // Keep one authentic older release and one unreleased rebuild in the same snapshot.
    File.WriteAllBytes(Installed("Upgrade"), originalUpgrade);
    var previous = LocalSync.Review(root, backups, LocalCatalog(), releaseInfo).Apply([name, "Upgrade"], true);
    var previousFolder = backups.Folder(previous.Id);
    Expect(Inventory.Hash(Path.Combine(previousFolder, name + ".dll")) == oldLocal &&
        Inventory.Hash(Path.Combine(previousFolder, "Upgrade.dll")) == upgrade.Before &&
        previous.Data.Files.Length == 2 && previous.Data.Reason == "Before sync", "Backups do not contain the original verified DLLs");
    Expect(Inventory.Hash(Installed(name)) == local.Sha256 && Inventory.Hash(Installed("Upgrade")) == Inventory.Hash(Staged("Upgrade")) &&
        Inventory.Hash(Installed("Newer")) == newerLocal && !Directory.Exists(Path.Combine(game, "NotInstalled")) &&
        keep.All(path => File.ReadAllText(path) == "local:" + Path.GetFileName(path)), "Local sync changed the wrong files");
    var downgrade = LocalSync.Review(root, backups, LocalCatalog(), releaseInfo);
    Expect(downgrade.Changes.Single().Name == "Newer", "Already synced DLLs were offered again");
    downgrade.Apply(["Newer"], true);
    Expect(Inventory.Hash(Installed("Newer")) == Inventory.Hash(Staged("Newer")) &&
        LocalSync.Review(root, backups, LocalCatalog(), releaseInfo).Changes.Count == 0 &&
        !Directory.EnumerateFileSystemEntries(game, ".*").Any(), "Approved downgrade failed or left temporary files");
    Console.WriteLine("Passed: verified local sync, no-op, selection, settings, downgrade consent and rollback after stale review");

    // A fresh process can recover a single DLL without any corresponding staged files.
    var store = new LocalBackups(backups.Root, game);
    var warnings = new List<string>();
    Expect(store.History(warnings.Add).Any(s => s.Id == previous.Id) && warnings.Count == 0, "Missing snapshot in backup history");
    var otherInstall = new LocalBackups(backups.Root, Path.Combine(sandbox.FullName, "OtherMods"));
    Expect(otherInstall.History(warnings.Add).Count == 0, "Backups crossed installation boundaries");
    Reject(() => otherInstall.ForRestore(previous.Id), "another installation");
    Reject(() => store.ForRestore("../" + previous.Id), "identifier");
    var upgradeDir = Path.GetDirectoryName(Staged("Upgrade"))!;
    Directory.Move(upgradeDir, parked);
    var withoutHistory = LocalSync.ReviewRestore(root, store, previous.Id, syncNames, releaseInfo);
    Expect(withoutHistory.Changes.Count == 0 && withoutHistory.Skipped.Count == 2,
        "Backup integrity alone must not authorize either an unpublished DLL or one missing from GitHub");
    Reject(() => withoutHistory.Apply([name], true), "verified local");
    var earlier = beforeSync.Single(p => p.Name == "Upgrade") with { Version = upgrade.Installed, Sha256 = upgrade.Before };
    var history = new GitHubReleases(releaseLines + "\n" + Asset(earlier));
    var restore = LocalSync.ReviewRestore(root, store, previous.Id, syncNames, history);
    Expect(restore.Restoring && restore.Changes.Single() is { Name: "Upgrade", Preselected: false } &&
        restore.Skipped.Single().Contains(name), "Only the verified older release should be offered for manual restore");
    Reject(() => restore.Apply([name, "Upgrade"], true), "verified local");
    Reject(() => restore.Apply(["Upgrade"], false), "downgrade approval");
    var undo = restore.Apply(["Upgrade"], true);
    Expect(Inventory.Hash(Installed(name)) == local.Sha256 && Inventory.Hash(Installed("Upgrade")) == upgrade.Before &&
        undo.Id != previous.Id && undo.Data.Reason == "Before restore" && undo.Data.Files.Single().Sha256 == upgrade.After,
        "Partial restore changed unselected files or failed to preserve its own undo snapshot");
    var restoreUndo = LocalSync.ReviewRestore(root, store, undo.Id, syncNames, history);
    Reject(() => restoreUndo.Apply(["Upgrade"], false), "explicitly approve");
    restoreUndo.Apply(["Upgrade"], true);
    Directory.Move(parked, upgradeDir);
    Expect(Inventory.Hash(Installed("Upgrade")) == upgrade.After && keep.All(path => File.ReadAllText(path) == "local:" + Path.GetFileName(path)),
        "Restoring the undo snapshot did not recover the release or modified settings");
    File.AppendAllText(Path.Combine(previousFolder, "Upgrade.dll"), "tampered");
    Reject(() => restore.Apply(["Upgrade"], true), "backup DLL changed");
    Reject(() => LocalSync.ReviewRestore(root, store, previous.Id, syncNames, history), "backup DLL does not match");
    File.AppendAllText(Path.Combine(previousFolder, "manifest.json"), " ");
    Reject(() => store.ForRestore(previous.Id), "manifest");
    Expect(store.History(warnings.Add).All(s => s.Id != previous.Id) && warnings.Count == 1 &&
        Inventory.Hash(Installed(name)) == local.Sha256, "Tampered backup was trusted or damaged the current installation");
    Console.WriteLine("Passed: approval policy, durable backups, isolated selective restore, undo restore and tampering checks");

    var journal = new PublishingJournal(sandbox.FullName, 44);
    using var gate = journal.Lock();
    Reject(() => journal.Lock(), "locked");
    journal.Save(new Entry(reviewed, Phase.Rejected, noHash.Id, null, "Rejected"));
    var replay = Publisher.Normalize(journal.Read(name)!.Request, false);
    Reject(() => noReleases.VerifyUploads([replay]), "Stage from GitHub");
    published.VerifyUploads([replay]);
    Expect(replay.ForceBinary && !replay.ListingOnly && replay.Tags!.SequenceEqual(settings.Tags) && Publisher.Confirmed(replay, repaired),
        "A saved forced request lost its content scope on retry");
    journal.Save(new Entry(create,Phase.Sending,null,Inventory.Hash(preview)));
    journal.Save(new Entry(create,Phase.Rejected,42,Inventory.Hash(preview),"Steam rejected the update"));
    var failed = journal.Read(name)!;
    Expect(failed.Id == 42 && failed.Request.Notes == create.Notes && failed.Request.Package.Fingerprint == local.Fingerprint, "Failed to retain private reservation");
    var privateShell = item with { Id=42, Metadata="", Title="", Visibility="Private" };
    var possible = Publisher.ResumePrivate(Scan(privateShell),create.Package,failed,42);
    Expect(Publisher.Describe(create with {Package=possible,Reservation=42}).Contains("RESUME PRIVATE #42"),"Review must identify the reserved ID");
    Reject(() => Publisher.ResumePrivate(Scan(privateShell),create.Package,failed with {Phase=Phase.Submitted},42), "Cannot safely resume");
    Reject(() => Publisher.ResumePrivate(Scan(privateShell with {Visibility="Public"}),create.Package,failed,42), "Cannot safely resume");
    Reject(() => Publisher.ResumePrivate(Scan(privateShell),create.Package,failed,7), "Cannot safely resume");
    Expect(new PublishingJournal(sandbox.FullName, 45).Read(name) == null, "Cross-account receipt exposure");
    Console.WriteLine("Passed: reserved-ID resume, uncertain result safeguards, session isolation and batch locking");
}
finally { sandbox.Delete(true); }
