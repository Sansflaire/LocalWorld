# LocalWorld — TODO

> **Read this at the start of every session.** It records work that is in the working tree
> but not in git, so a fresh session doesn't mistake it for finished, committed, or absent.

Last updated: **2026-08-25**

---

## ✅ Done and pushed

- **PanacheUI vendoring** (`461a9a5`, on `master`). The hand-rolled `PanacheUI` / `SkiaSharp`
  references and `CopyPanacheLibs` target were replaced with a single import of
  `PanacheUI.Consumer.props`. Verified with a clean Release build: all three DLLs land in
  the output. Icons are skipped for this plugin — nothing here calls `PUI.Icon` or
  `PUI.CloseButton`. Contract: [`../PanacheUI/CONSUMERS.md`](../PanacheUI/CONSUMERS.md).

---

## ⚠️ Uncommitted work in the tree — decide before shipping

**None of this is mine and none of it has been reviewed.** It was already in the working
tree on 2026-08-25 and is untouched. Do not `git add -A` this repo without reading it.

### Untracked — an entire subsystem, never committed

```
src/Firewall/
src/Windows/FirewallWindow.cs
src/Windows/PersonalInstanceMarker.cs
src/Windows/TestChecklistWindow.cs
src/Windows/TestInstructionsWindow.cs
src/World/DrawnBoxManager.cs
FIREWALL_STATUS.md
Research/7.1-Hyperborea-Packet-Firewall.md
```

A packet-firewall feature plus several windows. Because it is untracked, a `git clean` or a
fresh clone loses it outright.

### Modified but not committed

```
LocalWorld.json      pluginmaster.json          <-- version bump, looks like in-progress release prep
src/ActorManager.cs  src/Configuration.cs       src/Plugin.cs        src/StatusApi.cs
src/Windows/BrowserWindow.cs                    src/Windows/MainWindow.cs
src/World/PropManager.cs  src/World/PropRenderer.cs  src/World/WorldProp.cs
```

The two `.json` edits are a version bump, which suggests a release was started and not
finished. **Confirm the version state before triggering CI** — a half-applied bump plus a
push means CI tags a release from a tree that was never meant to ship.

---

## Before the next release

- [ ] Decide the fate of the untracked Firewall subsystem — commit, branch, or delete. It is
      one `git clean` from gone.
- [ ] Resolve the half-applied version bump in `LocalWorld.json` / `pluginmaster.json`.
- [ ] Read [`../BROKEN.md`](../BROKEN.md) before any commit / build / push, per the
      directory-wide rule.
- [ ] If this plugin ever gains a public CI release, its Package step must vendor
      `PanacheUI.dll`, `SkiaSharp.dll` and `libSkiaSharp.dll` into the zip. Shipping only
      `LocalWorld.dll` produces a plugin that throws `FileNotFoundException` for every user
      while working fine here. See [`../PanacheUI/CONSUMERS.md`](../PanacheUI/CONSUMERS.md).
