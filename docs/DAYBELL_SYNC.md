# DayBell synchronization contract

The normative cross-client contract is maintained in [PersonalHub](https://github.com/whobscr/personal-hub/blob/main/docs/DAYBELL_SYNC.md). This document is a Windows implementation checklist, not a competing protocol specification.

## Required behavior

- PersonalHub/PostgreSQL is the only source of truth for confirmed shared state.
- Local SQLite is the working copy and durable outbound queue.
- Create a stable UUID mutation ID once and persist the exact request payload and expected revision.
- Retry an attempted request byte-for-byte with the same mutation ID after ambiguous network failures.
- Process mutations FIFO per aggregate; do not rewrite attempted requests.
- Rebase only later, not-yet-attempted mutations after a successful response.
- Handle revision conflicts explicitly; never silently overwrite canonical server state.
- The Windows conflict center fetches a fresh snapshot before a decision. Keep-local creates a new mutation ID with the latest server revision; keep-server atomically applies the canonical aggregate and supersedes the local queue. A tombstoned server object cannot be silently resurrected by keep-local.
- Apply inbound events and persist the sequence cursor in one local transaction; ACK only after commit.
- Apply initial aggregate snapshot before switching a new session to replay.
- Schedule and execute alarms locally regardless of network state.
- Project confirmed server state to Calendar only after server commit. Calendar fallback is permitted only while PersonalHub is genuinely unreachable; a Calendar write never confirms a server mutation.

## Android parity requirements

The Windows client must match Android's semantics for mutation IDs, immutable retry payloads, receipts and optimistic revisions; recurrence-series ordering and occurrence exceptions; tombstones; 409 conflict pause, convergence detection and explicit resolution; snapshot completion, durable per-session cursor and replay ACK; server-first Calendar projection and outage-only fallback.

Do not infer API routes or JSON payloads from this checklist. Read the actual server module and shared PersonalHub contract before implementing network code.
