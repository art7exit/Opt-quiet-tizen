# Portability to older Tizen (5.5 and 6.0)

This is a desk assessment, not a tested result. The project is a case study for
one exact model and firmware; the notes below estimate what porting Quiet Home
to Tizen 5.5 and 6.0 TVs would take. Nothing here has been run on a 5.5 or 6.0
device. Treat every API-level and runtime mapping as "confirm against TizenFX
release notes for the target build before relying on it."

Two separate questions hide inside "make it work": running the launcher as an
app, and making it the actual home (boot and Home-button) screen. They have very
different answers.

## 1. Running the launcher as an app

Feasible on 6.0 with moderate rework, and on 5.5 with more. The main obstacles:

### Managed runtime (the primary blocker)

The launcher targets `net6.0`. That runs on the tested TV because it is Tizen 9.
Older platforms ship older .NET: Tizen 6.0 is approximately .NET Core 3.1, and
5.5 is older still. A `net6.0` assembly will not load there, and a runtime
cannot be bundled onto these devices. Each target therefore needs a retarget
(roughly `netcoreapp3.1` for 6.0, older for 5.5) plus an audit of the base class
library, `System.Text.Json`, and any newer C# language features in use.

### NUI API gaps

The CleanFrame look depends on view properties newer than these platforms:

- `BorderlineWidth` / `BorderlineColor` / `BorderlineOffset` (used throughout the
  glass panels and focus rings) arrived around TizenFX API 9 (Tizen 6.5). They
  are absent on both 5.5 and 6.0, so the glass rims must be dropped or gated.
- `CornerRadius` (used throughout the tiles and dock) arrived around API 8
  (Tizen 6.0). Present on 6.0, likely absent on 5.5, so rounded corners would be
  flattened there.
- `FittingMode`, `SamplingMode`, `ReleasePolicy`, `Color`, and `Vector4` are old
  enough to be available on both.

The code already has a compile-time variant switch (the unprivileged "lite"
build). Gating the newer NUI properties behind `TIZEN60` / `TIZEN55` defines, so
older NUI gets a flatter look, fits that existing structure.

### Native interop

The launcher dlopens Samsung shared objects by soname for sound, source and
input selection, settings, vconf and application enumeration. These most likely
exist on TV 5.5 and 6.0, but symbol and behavior parity must be verified per
build. For example, the volume setting on the tested firmware is stored through
the buxton2 backend; an older firmware may differ.

### Also required

- Matching private TizenFX reference assemblies for the target API level to
  compile against, obtained from a device or a permitted SDK (never uploaded).
- The package manifest `api-version` lowered to the target platform.
- Per-device distributor signing, as always.

## 2. Making it the home (boot and Home-button) screen

This does not carry over. On the tested model it relies on an exact chain: a
root path specific to that Tizen 9 build, a writable privileged host application
to swap into, correct SMACK labels, home and remote-key routing, and signing
specifics. On a 5.5 or 6.0 TV none of that is established. It would require a
separate privilege path per firmware, which may not exist, plus a new writable
host. That is open-ended research with an uncertain outcome, and it is outside
this project's single-model scope.

A developer-mode sideload (no root) could let the app run on 5.5 or 6.0, but a
sideloaded app cannot become the boot or Home-button screen without the
privileged routing, which is the whole point of Quiet Home.

## Bottom line

- As a launchable app: yes on 6.0 (moderate), yes on 5.5 (more). Mainly a
  runtime retarget plus a NUI downlevel pass.
- As the replacement home: not with the current tooling. It needs a
  per-firmware root path that is not proven to exist on those devices.

The cheapest first proof, if this is pursued, is a downlevel developer-mode
sideload on a 6.0 TV (retargeted runtime, borderlines gated) to validate the app
layer before touching the much harder home-install question. See
[recovery](09-recovery.md) for why the home-install side must stay reversible and
model-specific.
