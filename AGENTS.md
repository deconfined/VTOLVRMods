# VTOL VR Mods

## “Commit, tag, push, stage”

When the user requests this workflow, carry it through GitHub release verification and local staging. Use `deconfined/VTOLVRMods` and the mod names in `WorkshopRelease/ReleaseMods.json`, not the archived repositories.

1. Identify the affected mods from the requested changes, including any shared changes that affect shipped packages. Preserve unrelated work. Bump each affected mod's version independently in `Properties/AssemblyInfo.cs` or its `.csproj`. Use the next patch version for fixes unless a different version is appropriate or requested. Don't bump an already prepared release twice.
2. Write player-facing notes in `<Mod>/ChangeNotes/vX.Y.Z.txt`. Use plain text, one unindented bullet per line. No BBCode or Markdown formatting. BBCode belongs in the Workshop description.
3. Run `./Build.ps1 -Mod F16RealismMod,F22RealismMod` with the actual affected names to build and run their regression checks. Run `./Build.ps1` for shared build changes. Resolve release failures before proceeding.
4. Commit the scoped changes with descriptive messages. Push the release commit to `main` through the repository's normal process and verify its GitHub Actions run succeeds.
5. Create one new annotated `<Mod>/vX.Y.Z` tag per released mod at the validated commit on `main`. Match the assembly version exactly. Push each tag individually, never in bulk. Never move an existing release tag.
6. Watch each tag's GitHub Actions run through completion. Confirm the matching GitHub release contains `<Mod>.dll`, `<Mod>.pdb` and `item.json`. Do not substitute an older release or a local build if publication fails.
7. Run `./WorkshopRelease/WorkshopPublisher.exe stage F16RealismMod F22RealismMod` with the actual released names, separated by spaces. Verify the downloaded checksums and expected versions in `WorkshopRelease/<Mod>/`. Report commits, tags, CI results and staged versions.

**Listing-only changes:** Commit and push the source mod's `workshop.json` or thumbnail without a version bump, tag, GitHub release or binary restage. Publisher reads these files directly. Documentation-only changes also need no mod release.

**GitHub builds only.** Use local mod builds for development checks, never for staging, local installation, backup restore or Workshop uploads. Use the published GitHub release and verify the asset checksums. If verification fails, stop rather than substituting a local build. Listing-only edits do not replace mod files.

**Staging is not installation or Steam publication.** Do not install into the game, create Steam listings or submit Workshop updates unless the user explicitly requests that action. Keep private build references, generated packages and local backups out of commits.
