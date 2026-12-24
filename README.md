# VTOL VR Mods

Each mod has its own folder, version, GitHub releases and Steam Workshop item. Report issues in [the shared tracker](https://github.com/deconfined/VTOLVRMods/issues) with the mod name, version and steps to reproduce. The [releases page](https://github.com/deconfined/VTOLVRMods/releases) lists mods together; look for the **mod name** before the version.

| Mod | Workshop | Requirements |
| --- | --- | --- |
| [CustomAircraftAdapter](CustomAircraftAdapter/) | [3854413030](https://steamcommunity.com/sharedfiles/filedetails/?id=3854413030) | Aircraft are optional alternatives |
| [F16RealismMod](F16RealismMod/) | [3854415833](https://steamcommunity.com/sharedfiles/filedetails/?id=3854415833) | F-16C Viper `3346173029` and adapter |
| [F22RealismMod](F22RealismMod/) | [3854414769](https://steamcommunity.com/sharedfiles/filedetails/?id=3854414769) | F-22A Raptor `3496539010` and adapter |
| [A10RealismMod](A10RealismMod/) | [3854416304](https://steamcommunity.com/sharedfiles/filedetails/?id=3854416304) | A-10D Warthog `3421380376` and adapter |
| [AH94StabilityMod](AH94StabilityMod/) | [3859394666](https://steamcommunity.com/sharedfiles/filedetails/?id=3859394666) | AH-94 DLC |
| [AGM89SeaskimFix](AGM89SeaskimFix/) | [3854414086](https://steamcommunity.com/sharedfiles/filedetails/?id=3854414086) | None |
| [RadarGuidanceRealism](RadarGuidanceRealism/) | See mod folder | None |
| [IRGuidanceRealism](IRGuidanceRealism/) | See mod folder | Replaces IR Sun Lock |
| [AIM260JATM](AIM260JATM/) | See mod folder | Aircraft mods and Radar Guidance Realism are optional |
| [AIM424Malice](AIM424Malice/) | See mod folder | Aircraft mods and Radar Guidance Realism are optional |
| [CustomSoundsFix](CustomSoundsFix/) | See mod folder | CheeseMods' CustomSounds `3311941009` |

## Build and test

Use Windows, PowerShell 7, a current .NET SDK, VTOL VR and the VTOL VR Mod Loader. Run commands from the repository root. Open `VTOLVRMods.slnx` to work on the projects together. Building the desktop utility also requires the .NET 10 Windows Desktop runtime and Steam's VTOL VR Mod Uploader tool. Game, loader and Steam assemblies are not distributed here.

```powershell
.\Build.ps1                             # Build and test all release mods
.\Build.ps1 -Mod F16RealismMod,F22RealismMod
.\Build.ps1 -Mod AIM260JATM -Output .\flight-tests
```

The build writes only `<Mod>.dll`, `<Mod>.pdb` and `item.json` to `artifacts\<Mod>` by default. For non-default installations, `-DependenciesPath` accepts a directory with `Game` and `Loader` subdirectories containing the managed references. For direct `dotnet build`, set `VtolManaged` and `ModLoaderManaged` to the two managed directories.

Changes in `Shared/TacticalDisplay/` build and test both `F16RealismMod` and `F22RealismMod`. Each aircraft ships its own copy in its DLL; neither requires the other at runtime.

## Release one mod

1. Set that project's version in `Properties/AssemblyInfo.cs` or its `.csproj`. Add `<Mod>/ChangeNotes/vX.Y.Z.txt` with plain text, one unindented bullet per line, no Markdown or BBCode. Update the listing in `<Mod>/workshop.json` and the source thumbnail if needed.
2. Merge to `main`. The [shared workflow](https://github.com/deconfined/VTOLVRMods/actions/workflows/build.yml) builds affected mods in parallel. Changes under `WorkshopRelease/` run Publisher checks and packaging independently. A mixed change builds Publisher and only the affected mods. `Build.ps1` and `Directory.Build.*` select all mods. Changes to `WorkshopRelease/ReleaseMods.json` or the workflow itself, and manual runs, check both Publisher and all mods.
3. After validation, tag the commit on `main` with the exact folder name and version, e.g. `F16RealismMod/v2.0.6`. Push that tag individually. Only that mod is built and released; the assembly version must match the tag. The release includes the tested package and version-specific notes. Never move an existing release tag.

Pushes and pull requests that change only Markdown, `WORKSHOP_GUIDE.txt`, `workshop.json`, Workshop thumbnails or `ChangeNotes/*.txt` skip CI. In mixed changes, those files don't add builds. Loader manifests (`item.json`), model textures and other build inputs still count. A listing-only edit does **not** need a new DLL version, GitHub release or tag. GitHub Actions never signs in to Steam or uploads Workshop items.

## Workshop Publisher

Build the utility once, or extract `WorkshopPublisher.exe` from the **WorkshopPublisher** artifact of any successful `workshop` job into `WorkshopRelease`. Keep it in the checkout next to `ReleaseMods.json`.

```powershell
dotnet publish .\WorkshopRelease\Publisher\WorkshopPublisher.csproj -c Release
.\WorkshopRelease\WorkshopPublisher.exe
```

Sign in to Steam as the item owner and authenticate GitHub CLI (`gh auth login`). **Stage from GitHub** downloads the highest stable version of each selected mod and verifies the published checksums, DLL names and versions before replacing the selected staging folders. It never builds mods, installs them or uploads to Steam. Use `Build.ps1` for development checks only.

Publisher verifies the staged DLL, `item.json` and symbols against the exact GitHub release before reviewing or submitting Workshop files. A matching version alone isn't enough. If verification fails, use **Stage from GitHub**; neither **Force binary update** nor downgrade approval bypasses this check. Listing-only edits can still update text, tags or artwork without uploading files from the package.

- The source directory owns `workshop.json`, `thumbnail.jpg` or `thumbnail.png`, and `ChangeNotes/`. **Save metadata** saves those listing fields locally. **Refresh** compares them with Steam. The local listing wins, including visibility. Don't retarget `WorkshopId` to another mod. A null `Thumbnail` preserves the current Steam image. An image must be under 1 MiB.
- **Select changed** includes both package and listing changes. **Dry run** checks the batch; **Review updates** shows exactly what will be sent. Only final approval submits it. A listing-only update leaves the DLL and loader settings alone. An **Unverified** legacy DLL hash requires explicit selection for a binary update.
- To repair a missing Steam DLL hash while changing tags or other listing fields, open the existing mod and check **Force binary update**. This selects the mod and includes the staged package, loader hash and listing edits in one upload. **Dry run** shows the version and hash before approval. Deselecting the mod or refreshing resets the override. It is never saved in `workshop.json`.
- **Sync local installation** is separate from Steam uploads. Close VTOL VR. Publisher compares installed DLLs and debug symbols (PDBs) with the staged GitHub releases. It skips missing installs and verifies both files against the same release tag. If that release includes a PDB but the staged copy is missing or incorrect, stage the mod again. Releases without symbols leave local PDBs alone.
- **PDB only** means the DLL already matches GitHub. These repairs are preselected and add or replace the PDB without rewriting the DLL. Matching symbols help debuggers show source lines; they do not change gameplay. Expand an entry for the SHA-256 hashes.
- For DLL changes, only equivalent rebuilds and upgrades from a known release are preselected when the source checks are clear. Differences, unknown provenance, missing Git history, unreleased work and downgrades require manual review and approval. Expand an entry for the managed-code comparison, resources, Git history and build identity. Source warnings do not prove the installed DLL contains those changes, and static comparison cannot prove identical in-game behavior.
- **Sync selected** backs up the original files under `%LOCALAPPDATA%\VTOLVRMods\WorkshopPublisher\Backups` before applying any changes. Settings, manifests and source files are untouched. **Restore backup** verifies saved files against GitHub and backs up the current files first. Old DLL-only backups leave symbols alone. Restoring a snapshot taken before a PDB was added can remove that PDB with approval. Unpublished builds stay in the backup but cannot be installed by Publisher. Backups are not automatically pruned.
- Use **Create private** for new items. Check multiple mods and choose **Review uploads** to create them together. Verify each private listing, set Required Items on Steam, then change `Visibility` in the source file when ready. Commit the assigned Workshop ID and saved metadata. Keep change notes plain; BBCode belongs in descriptions.
- A batch isn't atomic. Use **Verify uploads** before retrying uncertain submissions. `retry` is for confirmed rejections. Keep the account-specific receipts under `%LOCALAPPDATA%\VTOLVRMods\WorkshopPublisher` to avoid duplicate listings.

```powershell
cd WorkshopRelease
.\WorkshopPublisher.exe stage                         # All stable GitHub releases
.\WorkshopPublisher.exe stage AIM260JATM              # One stable GitHub release
.\WorkshopPublisher.exe status
.\WorkshopPublisher.exe compare                       # Read-only local vs. release comparison
.\WorkshopPublisher.exe publish --changed --dry-run
.\WorkshopPublisher.exe publish AGM89SeaskimFix --force-binary --dry-run
.\WorkshopPublisher.exe create AIM260JATM AIM424Malice --dry-run
.\WorkshopPublisher.exe verify
```

Use `--help` for overrides, `--offline` inspection and unattended approval. Non-default Steam paths can be set with `VTOL_UPLOADER_DIR` and `VTOL_MODS_DIR`. The publisher uses Steam's active session, not stored credentials.

For a new local installation, close VTOL VR and run `.\stage_workshop_release.ps1 -Mod F16RealismMod -InstallLocal` from `WorkshopRelease`. This downloads and verifies the GitHub release before installing it. Use **Sync local installation** to review changes to existing installs. Avoid loading a Workshop subscription and a local copy of the same mod simultaneously.
