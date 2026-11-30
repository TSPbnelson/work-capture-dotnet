# SPEC — Active‑Session Capture (fix the "wrong‑session blindness" bug)

**Status:** Draft for Brad's review — pick an option before any code is written (Rule 25).
**Author:** Claude + Brad, 2026‑11‑29
**System:** WorkCapture .NET agent (`projects/work-capture-dotnet`, `TSPbnelson/work-capture-dotnet`)
**Billing‑critical (Rule 22). Ships only through the Rule 42 release gate.**

---

## 1. The problem, in one sentence

The agent only ever sees the **one Windows session it was launched in**, so when your live
TIER3‑VM session isn't that session, it screenshots a dead desktop, logs no input, and stamps
your real work `disconnected` — silently, for the whole day.

## 2. Evidence this is real and chronic (from the 2026‑11‑29 audit)

- **11/24 reference case:** TIER3‑VM read `disconnected` with zero input (last‑input age climbing
  ~13 h unbroken) from midnight to **10:51:03**, then flipped `active` the instant your session
  realigned — while you were demonstrably running the Kage CMR #128699 commands before 10:51.
- **Six‑week audit (Oct 13 – Nov 29):** **354 of 965 (36%)** of Tier3/EIG Claude‑logged work turns
  fired while TIER3‑VM reported `disconnected`. **~63 of 155 session‑hours (40%)** overlapped
  "disconnected" windows. On ~8 days the agent captured **none** of that day's Tier3 work
  (10/26, 11/15, 11/16, 10/22, 11/25, 11/13, 11/17, 11/29).
- This **undercounts** the loss: hands‑on ScreenConnect work with no Claude session leaves no
  trace to detect, so the true blind time is larger.

## 3. Root cause (verified in source)

| Mechanism | Where | Why it blinds |
|---|---|---|
| Screenshot grabs the **process's own desktop** | `Capture/ScreenCapture.cs:62` — `Graphics.CopyFromScreen(Screen.PrimaryScreen)` | A disconnected session has no rendered desktop → black/empty grab → no frame saved |
| Input + session state are **per‑session, this process's session** | `Detection/ActivityRecorder.cs:213` `WTSQuerySessionInformation(WTS_CURRENT_SESSION,…)`; `GetLastInputInfo`; `KeystrokeRecorder.cs:385` `OpenInputDesktop` | All read the agent's own session, not the one you're using |
| Launched **into one session at logon, pinned there** | `scripts/Install-AutoStart.ps1:68` `schtasks /SC ONLOGON /RL LIMITED`, run‑as‑current‑user "only when logged on" | The agent lives in whatever session logged on; an RDP reconnect into a *new* session leaves it behind |
| **Single‑instance + session‑blind watchdog** keep it stuck | `Program.cs:18` `Mutex("WorkCapture_SingleInstance")`; `Install-AutoStart.ps1:42` watchdog = `if (-not Get-Process WorkCapture){ Start-Process }` | Once orphaned in a dead session, the watchdog sees it "running" and never starts one in the active session; the mutex would block a second anyway |

Net: interactive tray app + session‑local capture APIs + a watchdog that counts processes, not
sessions = the agent can run "healthy" for days while capturing nothing you do.

## 4. Options (lead with the simplest that actually works — Rules 24, 25)

### Option A — SYSTEM session broker *(recommended)*
A small **Windows Service** (`WorkCaptureBroker`, LocalSystem) owns the capture worker's lifecycle:
1. Watches sessions (`WTSRegisterSessionNotification` + `WTSEnumerateSessions` fallback poll).
2. Finds the **active interactive session** (state `WTSActive`, a real logged‑on user; not session 0, not the secure/lock desktop).
3. Ensures **exactly one** worker runs **in that session** via `WTSQueryUserToken` → `DuplicateTokenEx` → `CreateProcessAsUser` onto `winsta0\default`.
4. On any session change (connect / disconnect / logon / fast‑user‑switch), **migrates** the worker: flush‑and‑exit the old one, launch in the new active session.

The existing tray app becomes the **worker** — capture/upload/detection/redaction code unchanged;
it just always runs in the live session now.

- **Pros:** Correct for every case (RDP reconnect into a new session, console, user‑switch). Exactly one worker ⇒ **no double‑capture**. Truthful `active`/`locked`/`disconnected`.
- **Cons:** New service; admin install; `CreateProcessAsUser`/token code; broker↔worker lifecycle. Biggest test surface.
- **Rule 22 note:** double‑billing a minute is "worse than loss," so the exactly‑one‑worker guarantee is the point — only A gives it cleanly.

### Option B — Session‑aware watchdog (lighter, riskier)
Keep the per‑session tray app; make the single‑instance guard per‑session and the watchdog
start an instance **in the active session** when none exists there.
- **Pros:** No new service; smaller.
- **Cons:** Windows scheduled‑task session semantics on **RDP reconnect** (no fresh logon) are exactly the unreliable thing here; easy to end up with **two instances → double‑capture**, or still none in the right session. Fragile where it matters most.

### Option C — Detect, self‑exit, alarm (stopgap only)
Keep current agent; add detection of "my session is disconnected while another is active," then
self‑exit so a (fixed) watchdog relaunches, and raise an alert.
- **Pros:** Smallest.
- **Cons:** Same fragile relaunch‑lands‑in‑right‑session problem as B; doesn't *guarantee* capture. Really a mitigation, best paired with A as a safety net, not a fix on its own.

**Recommendation: Option A.** For a billing‑critical agent, the no‑double‑capture guarantee and
correct RDP‑reconnect handling are worth the extra build. B/C are listed honestly but I'd only
ship C's *alarm* piece as a safety net alongside A.

## 5. Design detail (Option A)

- **New:** `WorkCaptureBroker` service (LocalSystem, auto‑start). ~1 focused component.
- **Active‑session pick:** `WTSEnumerateSessions` → first `WTSActive` with a user token; treat the
  secure/lock desktop as `locked` (capture impossible/forbidden — correctly *not* a loss).
- **Worker launch:** `WTSQueryUserToken(sid)` → `DuplicateTokenEx` → `CreateEnvironmentBlock` →
  `CreateProcessAsUser(..., desktop "winsta0\\default")`. LocalSystem holds `SeTcbPrivilege`.
- **Handoff:** on session change, signal old worker to flush its activity bucket + upload queue and
  exit, *then* start the new one — no gap, no overlap in the activity stream.
- **Worker changes:** add a "managed" flag (exit when broker says its session is inactive / on
  broker signal); drop self‑auto‑start; keep the tray UI for the active user. **Capture, upload,
  client detection, MeetingRecorder, redaction, vision, updater all unchanged** (Rule 21 — no
  silent removal of existing behavior).
- **`session_state` truth:** worker reports `active`/`idle`/`locked` from the live session; broker
  writes `disconnected` only when there is genuinely **no** active interactive session (the one
  honest disconnected case).
- **Installer:** register the service; **remove** the old `ONLOGON`/watchdog tasks and the `HKCU\…\Run`
  entry so no rogue second instance can double‑capture (Rule 22). Admin required.
- **Out of scope here (tracked separately):** BRAD‑PC meeting recorder dead since 11/10 (own fix);
  multi‑monitor capture still PrimaryScreen‑only (pre‑existing limitation, note it).

## 6. Rollout — the Rule 42 gate (non‑negotiable)

1. **Distinct version** (propose **1.10.0** — minor bump signals the architecture change).
2. **Canary = TIER3‑VM** (the VM where the bug lives — ideal). Install broker; do real work;
   **RDP‑disconnect and reconnect into a new session** and confirm capture continues + `session_state`
   follows the live session.
3. `python3 system/work-capture-monitor/activity_checks.py --canary TIER3-VM` after 30+ min of real
   work → all PASS **with real activity behind it**.
4. One full workday on TIER3‑VM → next‑day `activity_checks.py <day>`: uncovered < 15 min, billed
   segments present; re‑run the 2026‑11‑29 audit query — blind‑turn rate should fall to ~0.
5. Golden check + before/after machine×client×status diff (Rule 22 Part 3 gate).
6. Only then tag the release for the fleet.
7. **Safety net (Option C alarm), shipped alongside:** alert when a VM reports `disconnected`
   during business hours while the Claude log shows that tenant's work — catches any regression the
   day it happens.

## 7. Who does what (Rule 40)

- **Claude:** broker + worker changes, installer, build (CI builds on push to
  `TSPbnelson/work-capture-dotnet`), the audit re‑run query, the safety‑net alert.
- **Brad (only he can):** install the canary on TIER3‑VM (admin), do real work + the
  disconnect/reconnect test, paste the canary output. Restart WorkCapture on TIER3‑VM now as the
  interim stopgap (re‑binds to your current session) until this ships.

## 8. Risks

- `CreateProcessAsUser`/token duplication is fiddly; budget test time.
- Installer **must** fully remove the old auto‑start, or a leftover instance double‑captures
  (worse than the bug — Rule 22).
- Lock‑screen / secure‑desktop handling must mark `locked`, not crash or mis‑capture.
- Service install needs admin on every VM at upgrade.
