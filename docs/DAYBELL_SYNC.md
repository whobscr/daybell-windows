# DayBell synchronization contract

The normative cross-client contract is maintained in [PersonalHub](https://github.com/whobscr/personal-hub/blob/main/docs/integrations/daybell/sync.md). This document is a Windows implementation checklist, not a competing protocol specification.

## Required behavior

Concurrent edits are resolved automatically using the UTC `updated_at` time of the user's last edit. No conflict center or manual version choice is part of the Windows client.

- PersonalHub/PostgreSQL is the only source of truth for confirmed shared state.
- Local SQLite is the working copy and durable outbound queue.
- Create a stable UUID mutation ID once and persist the exact request payload and expected revision.
- Retry an attempted request byte-for-byte with the same mutation ID after ambiguous network failures.
- Process mutations FIFO per aggregate; do not rewrite attempted requests.
- Persist the local edit timestamp (`updated_at`) with every mutation and send it unchanged on retries.
- On a stale revision, compare the latest local edit timestamp with the server `updated_at`: the later edit wins automatically; equal timestamps prefer the server.
- After a stale revision, fetch a fresh snapshot. Rebase the latest local edit with a new mutation ID when it is newer; otherwise atomically apply the canonical server aggregate and supersede the local queue. A later local edit may restore an older tombstone.
- Apply inbound events and persist the sequence cursor in one local transaction; ACK only after commit.
- Apply initial aggregate snapshot before switching a new session to replay.
- Schedule and execute alarms locally regardless of network state.
- Project confirmed server state to Calendar only after server commit. Calendar fallback is permitted only while PersonalHub is genuinely unreachable; a Calendar write never confirms a server mutation.

## Android parity requirements

The Windows client must match Android's semantics for mutation IDs, immutable retry payloads, receipts and optimistic revisions; recurrence-series ordering and occurrence exceptions; tombstones; 409 automatic timestamp reconciliation; snapshot completion, durable per-session cursor and replay ACK; server-first Calendar projection and outage-only fallback.

Do not infer API routes or JSON payloads from this checklist. Read the actual server module and shared PersonalHub contract before implementing network code.
