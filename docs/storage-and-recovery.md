# Storage and recovery

[Back to the quickstart](../README.md)

## How storage works

The replay persists synthetic session events and summaries in SQLite alongside the output file. Set `SESSION_DB` to choose another SQLite path. Summary writes use a version check, and editing or deleting a source event invalidates a dependent summary. A forget operation atomically removes the event and its derived summary, records a tombstone and queues the Qdrant deletion in SQLite. If Qdrant is unavailable, the deletion remains pending and searches for that owner and collection fail until a retry succeeds. The runner retries pending deletions on startup. Tests exercise a simulated failure and reopen the SQLite database before recovery.

For reduced-context policies, the runner includes the prompt, question, framing allowance, and selected text in a deliberately conservative UTF-8 byte estimate. The chat client separately sets a 128-token output limit. The estimate is not a model tokenizer and does not prove a provider request fits its context window. The full-history baseline intentionally bypasses the demonstration limit. Actual provider-reported usage is recorded separately when available.

Memory writes use Qdrant 1.20's conditional insert/update modes and an expected revision. A stable operation ID and content fingerprint make retrying the same write safe. Callers must retain the same operation ID and exact inputs across retries, including a process restart. A successful write returns the new revision. The store checks the saved operation and revision after the write. A competing later update can make that verification return a conflict even if the earlier operation briefly succeeded, so callers should re-read and reconcile ambiguous outcomes. Legacy points without a revision can be corrected with expected revision zero. Qdrant introduced update-only mode in 1.17. This companion is tested with 1.20.2.

SQLite and Qdrant are separate services, and the coordinator does not make their operations a single distributed transaction. The caller supplies the event-to-memory mapping and must establish that it is correct before requesting deletion. The prototype does not provide an authentication system, serialize searches against concurrent forget operations, automatically update Qdrant memories after a source correction, or erase backups and caches. A write racing a forget can reach Qdrant after deletion and remain there if the writer stops before its final tombstone check. Guarded reads hide that point, but physical deletion requires recoverable write coordination. The replay deletes a single event, and an assistant paraphrase of the constraint remains in another event. Its synthetic output and console logs also retain pre-deletion content. A production retention design must address these boundaries. Existing Qdrant volumes from older versions need a supported, backed-up upgrade path before reuse.

## Check that a record survives restart

For a manual restart check, start a dedicated Qdrant instance with gRPC exposed on localhost port 6334 and a persistent storage mount. Use a unique collection name beginning with `restart_test_` in both commands:

```sh
dotnet run -- restart-write restart_test_example
# Restart that dedicated Qdrant instance.
dotnet run -- restart-read restart_test_example
```

The read command verifies the record and deletes the named test collection after a successful check.

## Check that a forgotten record stays gone

To check that forgotten content stays absent after a restart, use a new dedicated SQLite file and a unique collection name beginning with `forget_test_`:

```sh
SESSION_DB=/tmp/agent-memory-forget-check.db dotnet run -- forget-write forget_test_example
# Restart the dedicated Qdrant instance.
SESSION_DB=/tmp/agent-memory-forget-check.db dotnet run -- forget-read forget_test_example
```

The second command reopens SQLite, rebuilds a summary from the remaining event, checks Qdrant, and removes the test collection. It leaves the probe database for inspection.

## Recover a pending deletion

To exercise recovery from a simulated failure, use a different new database and collection. The first command leaves a pending deletion and verifies that search is blocked. After restarting the dedicated Qdrant instance, the second command runs in a fresh process, retries the deletion, and performs the same absence and summary checks.

```sh
SESSION_DB=/tmp/agent-memory-pending-check.db dotnet run -- forget-fail forget_test_pending
# Restart the dedicated Qdrant instance.
SESSION_DB=/tmp/agent-memory-pending-check.db dotnet run -- forget-recover forget_test_pending
```

## Repair a conflicting legacy reservation

A legacy reservation conflict fails closed. To repair a reservation left under the wrong owner, stop all writers and deletion recovery processes and back up SQLite and Qdrant. With a trusted administrative client, inspect the exact Qdrant point and confirm its owner, then inspect `memory_owners` in SQLite for the exact collection and ID. If the point exists and its owner is confirmed, use a parameterized SQLite transaction to update the owner only where the collection, ID and observed incorrect owner all match. Verify that exactly one row changed and re-read both stores before restarting writers. If the point is missing, ownership is disputed, or direct Qdrant writers cannot be stopped, investigate before changing the reservation. This is an offline repair for the demo.
