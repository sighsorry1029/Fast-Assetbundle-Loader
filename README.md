# Fast Asset Bundle Loader

Fast Asset Bundle Loader can shorten Valheim startup by caching asset bundles from large mods. As you play, it prepares faster-loading copies of eligible bundles in the background. Later launches can reuse those copies.

## Loading times on my modpack

I timed these six setups using my usual modpack. The biggest difference I noticed was how quickly I reached the main menu. Loading into a world depends on which bundles it uses.

| Loading mods added to the modpack | Startup time |
| --- | ---: |
| None | 246 s |
| Fast Asset Bundle Loader | 170 s |
| StartupAccelerator | 202 s |
| LocalizationCache | 218 s |
| Fast Asset Bundle Loader + LocalizationCache | 145 s |
| Fast Asset Bundle Loader + StartupAccelerator | 127 s |

StartupAccelerator can affect how some mods load, so check that your mods work as expected if you use that combination.

## Installation

Install with your Valheim mod manager and launch the game as usual. For a manual install, place `FastAssetBundleLoader.dll` in `BepInEx/patchers/`. The cache runs locally, so you can use it when joining a server.

## Cache and settings

Profiles on the same computer share the default cache. If a mod update changes a bundle, the loader automatically caches the new version when the game loads it.

- **Windows cache folder:** `%USERPROFILE%\AppData\LocalLow\IronGate\Valheim\FastAssetBundleLoader\cache\v1`
- **To reset the cache**, close all Valheim instances and delete only the dedicated `v1` folder. It rebuilds as you play.
- **To use another drive**, set `CacheRootDirectory` to an absolute path in `BepInEx/config/sighsorry.fast_asset_bundle_loader.cfg` and restart Valheim. By default, the loader skips new entries when the cache drive has less than 10 GB free.

Inspired by [DiFFoZ's Faster Load AssetBundles Patcher](https://thunderstore.io/c/lethal-company/p/DiFFoZ/BepInEx_Faster_Load_AssetBundles_Patcher/).

[GitHub repository](https://github.com/sighsorry1029/Fast-Assetbundle-Loader)
