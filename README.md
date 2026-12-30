# s7o Plugins for TurboHUD Free (THF)

TurboHUD Free download link:
https://turbohud.razorfish.dev/p/turbohud-free.html

## Install

1. Install TurboHUD Free from the link above.
2. Download the `s7o_Plugins_v*.zip` asset from the [latest GitHub release](https://github.com/570ner/s7o-TurboHUD-Free-Plugins/releases/latest) and extract it into your TurboHUD Free folder so the files are here:

```text
../plugins/s7o/
```

Example:

```text
C:\TurboHUD\plugins\s7o\s7o_HUD_MENU.cs
```

3. Start TurboHUD Free.
4. Press **F8** in-game to open the **s7o HUD Menu**.

## Updates

Open **F8 > Main > s7o Updates**. Use **CHECK** to check GitHub, **UPDATE** to install an available release, or **FORCE** to reinstall the latest release. Installation requires confirmation. **CHANGELOG** opens a paginated view of the latest GitHub release notes. The panel’s controls and status messages support all 13 menu languages.

Updates replace files supplied by the release ZIP and preserve existing INIs, personal `*.override.txt` translations, and custom files outside the ZIP’s file list. The updater attempts to restore prior files if a replacement or version save fails. The installed version is recorded as `S7O_VERSION` in `plugins/s7o/settings/s7o_HUD_MENU.ini`. Restart TurboHUD Free after an update.

## Main menu

Default hotkey: **F8**

Use the HUD Menu to toggle plugins, change visual options, manage TTS alerts, set hotkeys, and control the built-in QoL tools.

## Plugin list

| Plugin | What it does |
| --- | --- |
| **s7o_HUD_MENU** | Main F8 menu for plugin toggles, visuals, TTS, hotkeys, and QoL controls. |
| **s7o_AutoUpdater** | Checks GitHub releases, displays release notes, and installs updates after confirmation. Open **F8 > Main > s7o Updates**. |
| **s7o_HoverTips** | Short hover descriptions for HUD Menu options, with support for all 13 menu languages. |
| **s7o_ArmoryBugFix** | Armory reliability fix for the crafted primal/Armory equip bug. Helps validate and retry failed build swaps. |
| **s7o_AutoLoot** | Auto pickup helper with item filters, improved material/reward pickup, stacked-loot speedup, inventory-full feedback, and optional Talk to Urshi with return assistance. Greater Rift reward cleanup can continue around leftover monsters and pauses when you take damage at low health. |
| **s7o_AutoSkill** | Timed and conditional skill automation. Detects supported Skill 1–4 and potion bindings and shares compatible Force Move and Force Stand Still keyboard bindings with Rathma, Pestilence RGK and HUD Menu AutoSnap. |
| **s7o_Auto_Gem_Upgrade** | Urshi gem upgrade helper with town portal timing. |
| **s7o_BannerSoundPlugin** | TTS/sound alert for banner drops. |
| **s7o_Buffs** | Movable shrine, pylon, class skill, item/gem, and class/follower cheat-death icons. Off by default, with size and opacity controls. |
| **s7o_DangerousSkillOverlays** | Extra danger overlays for boss and Rift Guardian attacks. |
| **s7o_DHStrafe** | Demon Hunter Strafe/primary helper. Defaults: **F3** start/stop, **F2** attack/move mode, **T** town portal sequence. |
| **s7o_DoorsMinimap** | Door indicators on the minimap. |
| **s7o_EliteHealthBars** | Elite/Champion health bars and offscreen elite indicators. |
| **s7o_ExitArchon** | Wizard Archon cancel helper. Default hotkey: **Space**. |
| **s7o_GenMonk** | Raiment Generator Monk assist with Dash and generator buff upkeep, elite and trash targeting, and party positioning. Hold **Space** for melee assist by default. Rebind it and the **Ctrl** Target Control key under **F8 > Toggles > Macros > Monk > Sanctified Raiment Monk**. When melee assist is released, GenMonk yields its automated inputs when it detects your manual Dash. |
| **s7o_Impale** | Sanctified Strafe assist for Impale and Multishot, including UE Multishot. Press **F3** to start or stop and **F2** to switch Combat/Speed modes. Enable it under **F8 > Toggles > Macros > Demon Hunter > Sanctified Impale / Multishot**. |
| **s7o_Inarius_RGK** | Close-range Inarius RGK targeting and Siphon Blood stack assistant with range, target-cycle and visual controls. |
| **s7o_InventoryMOD** | Extra inventory/material display, auto storage for stackables/primals/ancients, and merchant/shop helper for selling Gifts/Screams/gems. |
| **s7o_ItemSalvage** | Salvage helper with item protections, repair/fallback handling, and fast adaptive processing. |
| **s7o_KadalaHelper** | Kadala gambling helper. Hover a Kadala item and press **F2** to mark/unmark it, then press **F3** to spend shards on saved targets. |
| **s7o_KanaiCube** | Kanai helper for common cube tasks like reforge, upgrade rare, and material conversion. |
| **s7o_Localization** | Shared localization helper for the HUD Menu and supported plugin overlays, with editable language files and persistent personal translation overrides. |
| **s7o_MapCursor** | Customizable minimap mouse cursor with town visibility, multi-monitor positioning, and HUD Menu controls for color, size, and line thickness. |
| **s7o_MapViewer** | Native map geometry and collision/path queries for compatible plugins. Grid/debug controls are in F8 > Visual; developer examples are in `MapViewerData/README.md`. |
| **s7o_Minimap** | Expanded map overlay with explored/unexplored contrast, zoom, and arrow-key positioning. Configure its hotkey, color, and opacity in F8 > Visual. |
| **s7o_MonkDash** | Dashing Strike hold helper for qualifying Shenlong/Raiment Monks. Detects the active Dash binding and Spirit cost, helps preserve native charges on a hold, and allows deliberate taps to spend them. Configure door handling, floor portals, and navigation under **F8 > Toggles > Macros > Monk > Raiment Monk Dash**. Charge protection yields during a Channeling Pylon. |
| **s7o_MysticEnchant** | Mystic reroll helper. Select the stat you want to roll, then press the hotkey (**F3** by default). |
| **s7o_Oculus_Triune** | Oculus/Triune circle visuals. |
| **s7o_Paragon_Builds** | Saves and restores Paragon layouts per hero and Armory loadout. |
| **s7o_ParagonHelper** | Paragon point helper for faster profile-based point allocation. |
| **s7o_PartyInspector** | Party portrait info, skill/cooldown-style visuals, gem info, and expanded party inspection. Default expanded inspector hotkey: **F12**. |
| **s7o_PauseRecovery** | Automatically repairs a false paused state in multiplayer that can stop FreeHUD automation, with a recovery notification. |
| **s7o_Pestilence_RGK** | Necromancer Pestilence/RGK helper with adaptive elite/RG targeting, cached hover recovery, configurable targeting/teleport hotkeys, and optional Zei's 50-yard circle. |
| **s7o_Pylon_Alerts_TTS** | TTS alerts for pylons/shrines and related GR timing. |
| **s7o_Rathma** | Army of the Dead assist for Rathma Necromancers. Hold **Space** to target, stun, cast and reposition. Press **Ctrl** to cycle through trash, Juggernauts, other elites and automatic targeting. Configure both keys under **F8 > Toggles > Macros > Necromancer > Rathma**. |
| **s7o_RiftFishing** | Helps fish GR maps. Bad maps can be skipped/restarted, good maps can be announced and paused based on your map settings. |
| **s7o_RiftInfo** | Greater Rift info: timer/progress helpers, boss/push info, pylon/party status, and Stricken-related target info. |
| **s7o_Simulacrum_HP_Bars** | Simulacrum health bars with green/yellow/red HP color cues, own/party Sim toggles, and HUD Menu size controls. |
| **s7o_TipsHelper** | Visual helper for ancient/primal drops, inventory-full alerts, Trash HP Bars, health globes, progress orbs, player markers, and Blood is Power progress. |
| **s7o_TTS_Broadcast** | GR Party Chat TTS reads party messages aloud during Greater Rifts. A single letter on its own, uppercase or lowercase, expands to **M** (Move), **S** (Skip), **T** (Take) or **J** (Juggernaut). Configure under **F8 > Toggles > TTS Alerts**. |
| **s7o_TTS_EnablePlugin** | Small TTS helper/cleanup plugin. Leave it installed if using TTS alerts. |
| **s7o_WaveOfLight** | Monk bell and Cyclone Strike assist. Hold **Space** by default. Rebind or toggle hold-to-assist under **F8 > Toggles > Macros > Monk > Wave of Light Assist**. Manual Wave of Light play remains available with assist off. |
| **s7o_ZB_AutoSnap** | AutoSnap helper mainly for support/zBarb-style gameplay. |
| **s7o_ZDH_Helper** | zDH helper for Iceblink, Odyssey and Marked for Death uptime, with optional support-skill automation. |
| **s7o_ZoomAware** | Keeps overlays aligned at extended zoom. Off by default and requires access to Diablo III memory when enabled. Open **F8 > Toggles > Visual > Zoom Aware** for rebindable **Z**, **8**, and **9** hotkeys, custom presets down to **-10.00**, and a temporary map pulse. You can turn off its zoom controls while keeping overlay alignment active. |

## Movement keybindings

For best results, assign **Force Move** to a keyboard key in Diablo III. You can keep the mouse wheel as a secondary binding. AutoSkill checks the game's movement settings when you enter a game and after you close Options. The movement reader uses read-only access to Diablo III memory and supports client build **2.8.0.99920**. Mouse-only bindings and multi-key combinations are unsupported by this reader.

## Pandemonium Helper – Seasonal Theme

Track your kill streak, the next seasonal effect, progress toward it and the time remaining before the streak expires.

- Open **F8 > Toggles > Visual > Pandemonium Helper** to change the size, opacity, language, repositioning hotkey and individual display elements. The overlay can follow the HUD Menu language.
- Hold **F2** and move the mouse to reposition the overlay. Release to save its position. Double-tap **F2** to reset it.
- Adjust **Geyser highlight opacity** to change the fill. The default is **30%**. At **0%**, only the outline and countdown remain.
- Open **F8 > Toggles > TTS Alerts > Seasonal Effect TTS** to set an announcement stack count for each effect or turn individual alerts off.

### Optional Pestilence RGK and Rathma integration

While you hold the assist key, either build can move closer to elites or nearby groups to hit them with seasonal effects. For effects that follow you, such as falling chests and meteors, the assist can keep you close as enemies move.

Configure seasonal positioning separately for each build under **F8 > Toggles > Macros > Necromancer**. Expand **Pestilence RGK** or **Rathma** to change its settings.

The overlay and seasonal positioning have separate switches. You can use the tracker on its own or hide it while keeping seasonal positioning enabled. Pandemonium Helper is included in the pack. Both builds also work without it.

## Notes

* This plugin pack is built for **TurboHUD Free**.
* Most options can be toggled or adjusted from the **F8 HUD Menu**.
* Some plugins were created, borrowed, ported, or modified to work together with the HUD Menu.
* Thanks to [@kr33n](https://github.com/kr33n) for contributing the Wave of Light Assist hotkey and HUD Menu integration in [PR #3](https://github.com/570ner/s7o-TurboHUD-Free-Plugins/pull/3).
* Thanks to [@kr33n](https://github.com/kr33n) for the Auto Updater, HUD Menu integration, and translations in [PR #4](https://github.com/570ner/s7o-TurboHUD-Free-Plugins/pull/4) and the original bordered-window click corrections in [PR #6](https://github.com/570ner/s7o-TurboHUD-Free-Plugins/pull/6).
* Thanks to the anonymous contributor who shared the MonkDash plugin.
* If you find any bugs, please report them.
