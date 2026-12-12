# CU6979 privacy rebuild — suggested sequence for a reset TV (start from scratch)

Device: Samsung GU43CU6979UXZG, Tizen 9.0, build `T-KSU2ECDEUC-0090-...`.
Two toolsets are in play and they **overlap**:

- **Opt-quiet-tizen** (`profiles/*.json` + `tools/plan_cleanup.py`): reversible **registry
  app-disable** (persists on its own) and **/opt `ConditionPathExists` stop-markers** for a
  handful of services (persist on their own). No boot daemon.
- **samshush** (`cu6979-privacy-apply.sh`, `cu6979-startup.sh`, owner-helper): **runtime service
  masks** recorded in integrity-checked **journals**, made persistent by an on-boot
  **reapplication hook** (`parseinfo.sh` + `AT-HUB.service`). This is the ONLY way to persist a
  service that has no `/opt` gate and no effective app-disable.

Written 2026-12-12 after a live run where applying Opt-quiet-tizen first **blocked** samshush's
overlapping groups. This runbook fixes the ordering.

---

## The core lesson (why order matters)

samshush's privacy-control apply for any group that has **native app flags** first checks that
those apps are in their **ENABLED pre-state**, then disables them. If Opt-quiet-tizen already
disabled those same apps, samshush's guard sees "unexpected action" and **rolls the whole group
back** — so you never get its service masks or its journal, and therefore can't enrol them in the
boot hook.

Concrete collision seen: samshush `ads-analytics` wants `com.samsung.tv.adagent-service` +
`com.samsung.tv.targeted-ad-service` enabled; Opt-quiet-tizen's `advertising` group had already
disabled both → samshush refused → the 6 "reporting" telemetry units could not be persisted.

**Rule: run samshush's app-flag groups on a fresh TV (apps still enabled) BEFORE Opt-quiet-tizen
touches those same apps. Decide a single owner per target; never let both tools disable the same
app_id.**

---

## Ownership map (decide once, up front)

Pick ONE owner per target. Suggested split for this TV:

| Target | Owner | Why |
|---|---|---|
| `contents-recognition-service` (ACR) | **samshush** (`screen-recognition`) | runtime-mask-only, no `/opt` gate → needs the boot hook |
| 6 "reporting" units: `devicetracker`, `abnormal_user_behavior`, `issue_report_agent`, `emergency-log-transmitter`, `media-analytics-service`, `…media.analytics…busname` | **samshush** (`ads-analytics`) | runtime-mask-only; only reachable via `ads-analytics` |
| `adagent-service`, `targeted-ad-service` (app flags) | **samshush** (part of `ads-analytics`) | let samshush own them so `ads-analytics` applies cleanly — **exclude from Opt-quiet-tizen `advertising`** |
| always-on-voice / mic services (`aov-service`, `multi-assistant`, `farfieldvoice`, `voice-client`, `voice-app`, `ondevice-voice`, `bixby-prov`, `passthru`) | **samshush** (`voice`) | service masks need the boot hook; its `voice` group enrols them |
| `pisa-service`, `adagent-service.service`, `canalysis-daemon`, `context-aware-service`, `context-aware-agent`, `passthru-service` | **Opt-quiet-tizen /opt markers** | these units DO have persistent `!/opt/...` `ConditionPathExists` gates → clean, no daemon needed |
| SmartThings (all 10 records), Gaming Hub, Samsung Health, ambient-sound, aov-dashboard, adplayer, Bixby/Alexa **UI apps**, analytics apps not in a samshush group | **Opt-quiet-tizen** registry app-disable | pure AUL apps; registry disable persists on its own |
| `sp-kpi` | **nobody (can't)** | `WantedBy=sysinit.target`, no `/opt` gate, no app record, not in any samshush group → no durable off switch on this build. Leave it or accept runtime-mask-until-reboot. |

> Note the overlap on **adagent**: samshush masks `adagent-service.service` AND disables the app;
> Opt-quiet-tizen's `pisa-service` marker also stops `adagent-service` (shares the pisa marker).
> If samshush owns ads-analytics, you can drop `adagent-service` from the Opt-quiet-tizen
> advertising list to avoid double-ownership — or keep the pisa marker (harmless: two mechanisms
> both stop it). Just don't let Opt-quiet-tizen **app-disable** adagent/targeted-ad before samshush
> has applied ads-analytics.

---

## Suggested sequence (fresh / just-reset TV)

Pre-flight (read-only):
1. Verify identity on the device itself: model via SDB, firmware from **About This TV** (not the
   helper's `--firmware` declaration), runtime, schemas. Confirm build == profile build. **Stop and
   re-profile if it differs** — never fake the firmware arg.
2. Take a consistent registry snapshot (`sqlite3 .backup`) and keep a copy under `.local/` and on
   the TV. This is the baseline for every guard and every restore.
3. Build/confirm the samshush owner-helper: `tools/cu6979_ownerexec.py --output .local/cu6979-owner-helper`.

Phase A — **samshush first** (apps still enabled, so its guards pass):
4. `./cu6979-privacy-apply.sh screen-recognition`  → masks `contents-recognition-service` + journal.
5. `./cu6979-privacy-apply.sh ads-analytics`        → disables adagent/targeted-ad + masks the 6
   reporting units + journal. (Succeeds only because the ad apps are still enabled here.)
6. `./cu6979-voice-control-apply.sh` (or the voice group via privacy-control) → disables the voice
   apps + masks the mic/AOV service units + journal. Decide if you want hands-free voice gone.
7. Any other samshush groups you want persistent (`sound-sensor`, `presence`, …) — same pattern,
   **before** Opt-quiet-tizen disables their apps.
8. `./cu6979-startup.sh install` → enrols every **completed** journal into the boot hook. Then
   `./cu6979-startup.sh status` to confirm the enrolled list.
9. **Reboot. Verify** each enrolled unit is re-masked at boot: a `/run/systemd/system/<unit> →
   /dev/null` symlink with a **post-boot mtime** is proof (`/run` is tmpfs, wiped each boot).

Phase B — **Opt-quiet-tizen for the delta** (only what samshush didn't take):
10. Edit the profile so its groups do **NOT** list any app_id samshush now owns (adagent,
    targeted-ad, the voice apps, contents-recognition pieces, etc.). Keep: full SmartThings,
    gaming, health, ambient, aov-dashboard, adplayer, Bixby/Alexa UI apps, analytics apps absent
    from samshush groups, light-shell, tv-plus (as you choose).
11. `plan_cleanup.py --snapshot <fresh> --groups <...> --profile <profile> --output .local/plans/<g>-01`,
    review `apply.sql`/`restore.sql`, then apply via the transport with: `.backup` first,
    `PRAGMA quick_check` before+after, guarded `BEGIN IMMEDIATE` (aborts on drift), restore saved
    on TV + `.local/`.
12. Create the **/opt stop-markers** for the gated services:
    `pisa-service` (→ pisa + adagent), `canalysis-daemon`, `com.samsung.tv.context-aware-service`,
    `com.samsung.tv.context-aware-agent`, `com.samsung.tv.passthru-service`
    (marker dir `/opt/usr/share/systemd/system/`), then `systemctl stop` them.

Phase C — settings + verify:
13. In the TV menu (owner): **Support → Software Update → Auto Update = Off**
    (`db/menu/support/softwareupdate/autoupdate` → 0); confirm sound detection
    `db/tvsensor/EnabledSoundDetection` = False.
14. **Reboot and re-verify** the whole stack: registry flags persisted; gated services inactive;
    boot-hook units re-masked (post-boot mtime); mic/voice not running; `cu6979-startup.sh status`.
15. Physical: TV mic switch Off + mic-free remote (software can't cover the hardware path).

---

## Failure modes seen (and how to avoid them)

- **"Unexpected action or existing journal" on a samshush apply.** Two causes: (a) the group's app
  flags are already disabled (Opt-quiet-tizen ran first) — fix by ordering samshush first; (b) a
  **stale journal** from a previous failed apply blocks the retry — clean it via the proper restore
  **after** removing the hook (see next point), don't hand-delete samshush's journal.
- **"Remove automatic reapplication … before restoring".** samshush refuses to auto-restore a
  group's masks while the boot hook is installed. Correct order to redo a group:
  `cu6979-startup.sh remove` → `cu6979-privacy-restore.sh <group>` (or `runtime-restore`) →
  re-apply → `cu6979-startup.sh install`. Removing the hook restores the original hashed
  `parseinfo.sh`; re-install re-enrols completed journals.
- **Don't force a group twice.** A failed apply can leave orphaned `/run` masks + a half journal.
  Back out cleanly (restore the app flags you changed) rather than retrying into a dirty state.
- **UEP / "file is NOT signed".** You cannot execute a written `.sh` on the TV. Inline commands
  through the transport; writing `.sql`/data files and feeding them to `sqlite3` is fine.
- **Runtime masks die on reboot.** Only the boot hook (samshush) or `/opt` `ConditionPathExists`
  markers (Opt-quiet-tizen) persist. Never claim persistence without post-boot evidence.
- **AUL svcapps respawn in-session.** After a registry app-disable, a running svcapp (SmartThings,
  multi-assistant, passthru) is re-launched by a system daemon until reboot; the disable only takes
  effect at boot. Don't fight the respawn — verify after reboot.
- **Don't reboot inside the temporary root session**; let its cleanup finish first.
- **Never fake `--firmware`**; read it from About This TV. Stop on build drift.

---

## Known hard limits on this build
- `sp-kpi` and (unless samshush owns them from the start) the 6 reporting units cannot be made
  persistent any other way — no `/opt` gate, no app record, not individually enrollable.
- No decrypted-traffic audit has been done — full phone-home certainty needs network-level
  (router/Pi-hole) DNS blocking of Samsung ad/ACR/telemetry domains.
- Firmware updates can re-enable everything; keep Auto Update off (mitigation, not a guarantee).
- `org.tizen.menu`, HDMI, display, audio, networking, Bluetooth stay untouched.
