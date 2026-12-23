# Direct Reload & Painless Meds

**A lightweight QoL duo for SPT — Stalker-style reloading plus faster, penalty-free medical care.**

Tired of magazine Tetris mid-fight? **Direct Reload** lets you feed the magazine on your gun straight from the loose rounds you carry — no spare magazines required — and pick exactly which round goes in first. When things go wrong, **Painless Meds** speeds up medical care, removes the max-HP surgery penalty, and keeps animations in sync.

---

## Versions & compatibility

| SPT version | Mod version | Client artifact | Server artifact |
|---|---|---|---|
| **SPT 5.0.x** (IL2CPP / BepInEx 6) | **v2.0.0** | `direct-reload-50/client` | `direct-reload-50/server` |
| **SPT 4.1.x** (EFT 0.16.9.5) | v1.4.1 (frozen) | `direct-reload-41/client` | `direct-reload-41/server` |
| **SPT 4.0.x** (EFT 0.16.9.40087) | v1.2.0 (frozen) | `direct-reload/client` | `direct-reload/server` |

The **5.0 line is actively maintained**; the **4.1 line is frozen at v1.4.1** and the **4.0 line is frozen at v1.2.0**.

## Features

### Reload
- **Direct reload (Stalker-style):** press R with compatible loose ammo in reach (pockets / rig) — one reload animation plays and the magazine on your gun is filled from your loose rounds. **No spare magazine needed.**
- **Ammo selection wheel (hold R):** hold the reload key to open a radial menu of every compatible round you carry — icons, damage, penetration and available counts included. Scroll to flip pages (7 slots per page); release to select. Pick a priority round and every reload refills with it first, automatically falling back to the rest (highest penetration first) once it runs out. Default **AUTO** = highest penetration first.
- **Magazine hygiene:** every reload returns the magazine's old rounds to your rig before refilling — the priority round is loaded on top, and Tarkov feeds magazines from the top, so your chosen ammo is the first one fired.
- **Magazine + chamber compatibility enforced:** the wheel only ever lists rounds accepted by **both** the magazine and the weapon's chamber.
- **Covers standard magazine weapons** *and* **detachable-mag weapons with direct-feed support** (e.g. SKS-A style setups).
- **Pure internal-magazine weapons (Mosin, fixed-mag SKS) intentionally keep the vanilla one-by-one loading** — a deliberate realism/softcore balance point, not a bug.
- **Instant magazine ops:** filling or emptying magazines from your inventory completes instantly — great for stripping ammo off dead enemies.
- **Safe by design:** if there's no reachable ammo or no free slot to stow the current magazine, the reload is refused (with a toggleable native-style warning). Nothing is cheated in.

### FOV
- **Unlock the FOV cap:** the in-game base-FOV setting is no longer capped at 75 — the slider and the value clamp use a configurable range instead (default 50–110). Toggleable in the F12 menu.

### Medical
- **Faster medical use — and food & drink** (server-side): every medical item *and* every food/drink item is faster, using the same configurable multiplier and floor. Food can be excluded with `medUseTime.includeFood` (note: the food animation is still client-accelerated, so leaving food enabled is what keeps animation and use time in step).
- **Painless surgery:** surgical kits (CMS / Surv12 / Sanitar) restore blacked-out limbs **without the max-HP penalty**.
- **Batch surgery:** one surgical-kit use treats **all** blacked-out limbs (1 durability per limb).
- **Durability is only charged for limbs that actually healed:** every limb is restored, then read back — a limb that did not come back is never charged. Optional *Refund Durability On Cancel* returns the point when a surgery is interrupted before healing anything (off by default).
- **Synchronized animations (all items):** the medical/surgery animation is really sped up to match the faster use time — splints, tourniquets, injectors and pills play through completely instead of being cut off halfway.
- **Surgery skill compensation:** the animation is corrected for the Surgery-skill time reduction, so a maxed skill no longer leaves the kit closing after the limb is already healed.
- **Drug buff durations (optional toggle):** positive effect durations ×2.

### Fika
Fully multiplayer-safe. In Fika sessions the **host mirrors the reload fill/chambering on its own copy of your character**, keeping client and host in sync (verified with a dedicated headless setup on 4.0 and a local host session on 4.1).

---

## Requirements
- **SPT 5.0.x** (IL2CPP / BepInEx 6) → use v2.0.0 artifacts (`direct-reload-50/`)
- **SPT 4.1.x** (EFT 0.16.9.5) → frozen at v1.4.1 (`direct-reload-41/`)
- **SPT 4.0.x** (EFT 0.16.9.40087) → frozen at v1.2.0 (`direct-reload/`)
- BepInEx (bundled with SPT)

## Installation
Extract the release archive into your **SPT root** (it merges the directory layout):

**SPT 5.0.x / 4.1.x:**
- Client plugin: `BepInEx/plugins/RZDirectReload/RZDirectReload.dll`
- Server mod: `SPT_Runtime/user/mods/RZDirectReload/` (`RZDirectReload.Server.dll` + `config.json`)

**SPT 4.0.x:**
- Client plugin: `BepInEx/plugins/RZDirectReload/RZDirectReload.dll`
- Server mod: `SPT/user/mods/RZDirectReload/` (dll + config.json)

## Configuration
**Client (F12 menu → "Direct Reload & Painless Meds"):**

| Option | Default | Notes |
|---|---|---|
| Enable Direct Reload | on | the core feature |
| Show Reload Failure Notification | on | native warning on transaction failure |
| Enable Ammo Wheel | on | hold the reload key to select a priority round |
| Wheel Hold Threshold (ms) | 180 | holding longer than this opens the wheel |
| Fallback Reload Key | R | used only if the game key-bind cannot be read |
| Sync Med Animation Speed | on | match animation to server use time |
| Animation Speed Scale | 2.0 | = 1 / server `medUseTime.multiplier` |
| Enable Batch Surgery | on | all limbs in one use |
| Instant Magazine Load / Unload | on | instant mag ops |
| Unlock FOV Range | on | base FOV selectable beyond the vanilla 75 cap |
| Min / Max FOV | 50 / 110 | selectable base-FOV range |
| Debug Logging | off | troubleshooting |

**Server (`user/mods/RZDirectReload/config.json`):**
- `surgery.keepMaxHealthPercent` — 100 = no penalty (default)
- `medUseTime.multiplier` — 0.5 = half time (default), `minSeconds` floor
- `drugBuffs.multiplier` — positive buff duration ×2 (default)

## Notes
- Weapon reload behavior at a glance:

| Weapon type | Behavior |
|---|---|
| Standard magazine weapons | direct reload (one animation, no spare mag) |
| Detachable mag + direct-feed support (EXWIRS) | direct reload |
| Pure internal magazine (Mosin / fixed-mag SKS) | vanilla one-by-one loading |

- The ammo source follows the game's own "reachable items" rules — mods that expand what you can reach (e.g. Use Items Anywhere) automatically expand what the wheel and direct reload can pull from.
- **SPT 4.1 note:** the 4.1 softcore reload flags the stowed magazine as temporarily known during the reload transaction, mirroring the game's own drag operations — required by the 4.1 inventory observer system (`UnknownItemError` otherwise).

---

## Building from source

Requirements: **.NET SDK** and an **SPT installation matching your target line** to copy reference assemblies from (game/SPT binaries are not redistributed in this repository).

### SPT 5.0.x — `direct-reload-50/` *(actively maintained)*

Requirements: **.NET 10 SDK** and a local **SPT 5.0 installation** (pass `-p:SptDir=<path>` if not at `E:\Games\SPT_EFT_5.0`). Both client and server reference the game's `BepInEx/core`, `BepInEx/interop`, `BepInEx/plugins/sptushonka`, and `SPT_Runtime` assemblies directly (no manual DLL copying required).

```bash
./build.sh
# or individually:
dotnet build direct-reload-50/client -c Release -p:SptDir=/path/to/SPT_5.0
dotnet build direct-reload-50/server -c Release -p:SptDir=/path/to/SPT_5.0
```

### SPT 4.1.x — `direct-reload-41/` *(frozen at v1.4.1)*

1. Copy reference DLLs:
   - **Client** → `direct-reload-41/client/libs/`:
     `0Harmony.dll`, `BepInEx.dll` (from `BepInEx/core`), `spt-reflection.dll` (from `BepInEx/plugins/spt`), `UnityEngine.dll`, `UnityEngine.CoreModule.dll`, `UnityEngine.UI.dll`, `UnityEngine.UIModule.dll`, `UnityEngine.IMGUIModule.dll`, `UnityEngine.InputLegacyModule.dll`, `UnityEngine.TextRenderingModule.dll`, `UnityEngine.PhysicsModule.dll`, `Comfort.dll`, `Sirenix.Serialization.dll`, `Sirenix.Utilities.dll`, `Sirenix.Serialization.Config.dll` (from `EscapeFromTarkov_Data/Managed`), and **`hollowed.dll`** — the deobfuscated `Assembly-CSharp` contract used by all SPT 4.1 client mods:
     ```bash
     curl -L -o direct-reload-41/client/libs/hollowed.dll \
       https://raw.githubusercontent.com/sp-tarkov/modules/main/project/Shared/Hollowed/hollowed.dll
     ```
   - **Server:** the 4.1 server project restores `SPTarkov.Server.Core` from NuGet — no manual DLL copies needed.

2. Build: `./build.sh` (or `dotnet build -c Release` inside each project).

### SPT 4.0.x — `direct-reload/` *(frozen at v1.2.0)*

1. Copy reference DLLs:
   - **Client** → `direct-reload/client/libs/`:
     `0Harmony.dll`, `BepInEx.dll` (from `BepInEx/core`), `spt-reflection.dll` (from `BepInEx/plugins/spt`), `Assembly-CSharp.dll`, `UnityEngine.dll`, `UnityEngine.CoreModule.dll`, `Comfort.dll`, `Sirenix.Serialization.dll`, `Sirenix.Utilities.dll`, `Sirenix.Serialization.Config.dll` (from `EscapeFromTarkov_Data/Managed`)
   - **Server** → `libs/` (repository root):
     `SPTarkov.Server.Core.dll`, `SPTarkov.DI.dll`, `SPTarkov.Common.dll`, `SemanticVersioning.dll` (from your SPT server installation)
2. Build: `dotnet build -c Release` inside each project.

Outputs:
- 5.0 client: `direct-reload-50/client/bin/Release/net10.0/RZDirectReload.dll`
- 5.0 server: `direct-reload-50/server/bin/Release/RZDirectReload.Server/RZDirectReload.Server.dll`
- 4.1 client: `direct-reload-41/client/bin/Release/netstandard2.1/RZDirectReload.dll`
- 4.1 server: `direct-reload-41/server/bin/Release/RZDirectReload.Server/RZDirectReload.Server.dll`
- 4.0 client: `direct-reload/client/bin/Release/netstandard2.1/RZDirectReload.dll`
- 4.0 server: `direct-reload/server/bin/Release/net9.0/RZDirectReload.Server.dll`

## Project layout
- `direct-reload-50/` — SPT 5.0 line (client + server, IL2CPP / BepInEx 6) — **actively maintained**
- `direct-reload-41/` — SPT 4.1 line (client + server) — **frozen at v1.4.1**
- `direct-reload/` — SPT 4.0 line (client + server) — **frozen at v1.2.0**
- `build.sh` — builds the 5.0 line

## Credits & Acknowledgements

- **[SoftCoreMeds](https://github.com/QuietPillsHere/SPT-SoftCoreMeds)** by Doug (MIT License) — the batch-surgery feature in this mod was adapted from their surgical-kit implementation. Thanks for the open-source work!
- **Fontaine's FOV Fix** ([space-commits/SPT-FOV-Fix](https://github.com/space-commits/SPT-FOV-Fix)) — the FOV-unlock mechanism (re-binding the settings slider and replacing the value clamp) was implemented after studying their approach; independently re-implemented and ported to 4.1. Thanks for the reference points!
- **[txvicious](https://github.com/txvicious)** (MIT) — reported the reload hitch and shipped a reviewed companion packet in [issue #1](https://github.com/Diauo/direct-reload-painless-meds/issues/1). Two things in this mod come from that packet: the per-reload **ticket** that keeps overlapping reloads from mixing their ammo selection / created-item IDs, and the rule that the commit envelope must be sent even when a reload creates **zero new item IDs** (bulk stack moves). Their `KNOWN-ISSUES.md` also flagged the LIFO rollback order and the failed-step sync gap that this mod now handles.
- **Kirisame dish ([kirisamepositive](https://github.com/WYYQWQ1)) — [RZMedTiming](https://github.com/WYYQWQ1/SPT-RZMedTiming)** (MIT) — two ideas for the medical layer were referenced and re-implemented here: reading the Surgery skill bonus from the **local player** at use time instead of trusting a shared cached value, and restoring a limb and then **reading its state back** so surgical-kit durability is charged only when the limb really healed (plus the optional refund when a surgery is cancelled before healing anything). Their mod also bundles QuickMeds by BLACK HAWK (MIT), whose notes are where the "do not drive medical animation through `SetUseTimeMultiplier`" conclusion came from.

Details and per-file provenance: [ACKNOWLEDGEMENTS.md](ACKNOWLEDGEMENTS.md).

## License
MIT — see [LICENSE](LICENSE).
