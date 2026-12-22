# CustomSounds Betty & RWR Multiplayer Fix

**Target:** VTOL VR v1.13+ (`ModLoader.Framework` / Harmony)  
**Patches at Runtime:** [CheeseMods' CustomSounds (3311941009)](https://steamcommunity.com/sharedfiles/filedetails/?id=3311941009)

> **Pure Runtime Reflection Patch — Zero Bundled Code or Audio Assets:**  
> This repository has **zero compile-time dependency on `CustomSounds.dll`** and contains **no copied code or audio assets** from CustomSounds or any Betty/RWR voice pack. Full credit for the CustomSounds framework goes to **CheeseMods**.

## Version History

### v1.0.0 — Initial Release
- **First-Launch & Multiplayer Betty Activation Fix (`CustomSoundsPatch.cs`):** CustomSounds only assigns `CustomBetty.currentBetty` inside `Main.SceneLoaded()` when entering `ReadyRoom` (`2`) or `VehicleConfiguration` (`3`). When CustomSounds finishes loading after the initial `ReadyRoom` event and the player launches directly into Multiplayer (`CustomMapBase`), `currentBetty` remained `null` and Betty/RWR voice packs stayed stock. This patch resolves loaded Betty packs via reflection and ensures `currentBetty` is populated before vehicle audio/RWR components initialize.
- **Custom RWR Lock Blip Fix (`CustomSoundsPatch.cs`):** Works around a bug in CustomSounds' `Patch_DashRWR_Start` where `DashRWR.lockBlip` replacement was gated behind `betty.irMissileIncoming != null` instead of `betty.lockBlip != null`, restoring custom RWR lock tones (`RWRLockBlip`) for voice packs that omit `RWRIRMissileIncoming`.

### v1.0.1 — Warning Tones & Voice Pack Reloads

This patch gives the fixes already included in the v1.0.0 GitHub build a distinct version number.

- **Warning Tones:** When a voice pack omits an optional clip, the original warning tone and its loop setting stay intact. The fix also leaves other audio replacements in place.
- **Voice Pack Reloads:** The fix checks which voice pack is active after a reload instead of relying on the previous selection.

## Building

```powershell
dotnet build CustomSoundsFix.csproj -c Release
```

## AI Usage & Testing Disclosure

- **Where AI was used:** C# Harmony reflection patch implementation assistance and static IL inspection of `CustomSounds.dll` and `DashRWR`.
- **Where AI was NOT used:** Live VR/Multiplayer testing, diagnosing missing Betty & RWR audio in real `GameLog` sessions, and verifying runtime audio playback were performed by a human pilot. Zero AI-generated assets exist in this mod.
