# Steam Workshop publishing checklist (VTOL VR Mod Loader, AppID 3018410)

## Stage all six mods

Keep `WorkshopRelease` and the six mod repositories side by side. From `WorkshopRelease`, with the .NET SDK and the game and Mod Loader references required by the projects installed, run:

```powershell
.\stage_workshop_release.ps1
```

- For a release, update the version in each changed project's `Properties\AssemblyInfo.cs`. The default command restores and builds Release, then stages all six packages. Check the reported versions and hashes before uploading.
- Use `-SkipBuild` only with current `bin\Release\net472` outputs. Add `-InstallLocal` for local testing; use `-LocalModsDir` to override the default Steam installation's `VTOL VR\@Mod Loader\Mods` path.
- If staging fails, do not upload. Check any rollback warnings for retained backup paths before retrying.

## Uploader settings

1. Launch **VTOL VR Mod Uploader** (Steam Tools, AppID `3018440`). Accept the Workshop agreement if prompted. Update existing items by ID rather than creating duplicates. Keep new items private or friends-only until tested.
2. Paths below are relative to `WorkshopRelease`. Upload **only** the named mod folder, never the parent, `_WorkshopCopy`, or a source repository. Use the title and DLL name in that folder's `item.json`. Enable **Allow Load On Start** and **Show On Main List**.
3. For rows with a copy key, use `_WorkshopCopy\<key>_BBCode.txt` and `_WorkshopCopy\Thumbnails\<key>.jpg`. Check the preview is under 1 MB. Set **Required Items** on the Workshop page; those IDs are dependencies, not upload targets.

| Upload folder | Workshop ID | Required Items | Copy key |
| --- | --- | --- | --- |
| `CustomAircraftAdapter` | `3854413030` | None; the three aircraft are optional alternatives | `01_CustomAircraftAdapter` |
| `AGM89SeaskimFix` | `3854414086` | None | `02_AGM89SeaskimFix` |
| `F22RealismMod` | `3854414769` | F-22A Raptor `3496539010` and adapter `3854413030` | `03_F22RealismMod` |
| `F16RealismMod` | `3854415833` | F-16C Viper `3346173029` and adapter `3854413030` | `04_F16RealismMod` |
| `A10RealismMod` | `3854416304` | A-10D Warthog `3421380376` and adapter `3854413030` | `05_A10RealismMod` |
| `CustomSoundsFix` | Not recorded | CheeseMods' CustomSounds `3311941009` | No bundled BBCode or thumbnail |

- Publish or update the adapter before the three realism mods. Use `Vehicle`, `Multiplayer Compatible`, and `Host Enforced` for the adapter and realism mods; also use `Weapon` for the realism mods. For `AGM89SeaskimFix`, use `Weapon`, `Multiplayer Compatible`, and the appropriate lobby policy (`Client Side` or `Host Enforced`).
- For **CustomSounds Betty & RWR Multiplayer Fix**, check your Workshop submissions for an existing listing before creating one. Use its own ID, **not** the CustomSounds dependency ID. Prepare a separate preview and review the description from `CustomSoundsFix\item.json` before publishing.

## Smoke-test before making items public

1. Back up and move any of the six local development folders out of `VTOL VR\@Mod Loader\Mods` to prevent duplicate item IDs.
2. Subscribe to the Workshop items and dependencies, then start VTOL VR through Mod Loader.
3. Load each realism mod with its corresponding aircraft and the adapter. Check the standalone fix and `CustomSoundsFix` with CustomSounds installed. Review `Player.log` for load errors.
4. Confirm the six listings, previews, visibility and Required Items before making new items public.
