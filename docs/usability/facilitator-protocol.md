# Facilitator Protocol — M27 Usability Test

## Pre-session checklist

1. Generate a clean `laranet-vue` app (`cp .env.example .env && dotnet run -- key:generate && dotnet run -- migrate && npm ci && npm run build`).
2. Prepare a clean Laravel 12 Vue starter kit app (SQLite, migrated, built) for comparison.
3. Confirm the participant has only `docs/guide/` open for the LaraNet run (no peeking at framework source code).
4. Start screen/audio recording only with explicit consent. Have a stopwatch ready.

## Step timing breakdown

| Step | Label | Starts when... | Ends when... |
|---|---|---|---|
| S1 | Setup & first run | Participant opens generated app | Dashboard loads in browser |
| S2 | Model & migration | Participant begins `Announcement` | Migration applies cleanly |
| S3 | Policy | Participant begins `AnnouncementPolicy` | Policy class compiles/registers |
| S4 | Controller, FormRequest, Vue page | Participant starts routes/UI | Create/list/delete works in browser |
| S5 | Queued mail | Participant starts mailable/dispatch | Queued mail logged or faked |
| S6 | Feature tests | Participant opens `tests/` | All 3 feature tests pass |

## Definition of "stuck"

Mark a participant as **stuck** when any of the following occurs:
- **> 3 minutes** with no forward progress on the current step.
- **3+ repeated** identical compiler, migration, or runtime errors.
- Explicit request for help.

## Allowed help (tiered)

- **Tier 0 (0–3 min):** Silent observation. Neutral think-aloud prompts only (*"What are you expecting to happen?"*).
- **Tier 1 (after 3 min stuck):** Point to a section heading in `docs/guide/` without giving the code answer. Log as `T1`.
- **Tier 2 (after 6 min stuck):** Give the minimal syntax hint required to unblock the session. Log as `T2 (assisted)`.
- **Hard stop (10 min stuck on one step):** Step in to unblock, record the step as `abandoned/assisted`, and continue.

Never edit the participant's code before the 10-minute mark.

## Proposed pass criteria (agree with owner before testing)

- **Completion:** Participants finish the brief without help on framework internals.
- **Time margin:** LaraNet total time is **≤ 1.35×** the participant's (or baseline) Laravel completion time (+35% first-contact margin).
- **Assistance ceiling:** ≤ 1 Tier-2 hint per participant, 0 unrecoverable blockers.
- **Follow-up:** Every recorded friction item has an owner in `friction-list.md`.
