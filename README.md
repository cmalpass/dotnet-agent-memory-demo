# Agent memory companion (work in progress)

A .NET 10 prototype exploring conversation windows and retrieval with Qdrant. This repository is under development and its current output is not an evaluation of model answer quality.

Run `docker compose run --build replay` to start Qdrant and save a deterministic context inspection to `results/replay.json`. Run `dotnet test tests/tests.csproj --filter 'Category!=Integration'` for unit checks. Set `QDRANT_TEST_HOST` and run `dotnet test tests/tests.csproj --filter 'Category=Integration'` to execute the integration check against a Qdrant gRPC endpoint on port 6334.

The optional prototype `dotnet run -- replay results.json --live` calls an Ollama endpoint at `OLLAMA_URL` (default `http://localhost:11434/`) using `qwen2.5:3b` and `nomic-embed-text`, and Qdrant on `QDRANT_HOST`. This path requires both services and models provisioned in advance. To run through Compose:

```sh
docker compose --profile live up -d ollama
docker compose exec ollama ollama pull qwen2.5:3b
docker compose exec ollama ollama pull nomic-embed-text
REPLAY_SOURCE_REVISION="$(git rev-parse HEAD)" docker compose --profile live run --rm --build live-replay
```

Use a clean checkout when attributing a run to its Git revision. For a host run, prefix the command with the same `REPLAY_SOURCE_REVISION` assignment. The live JSON records that revision when supplied and resolves both model digests from Ollama at the start and end of the run. Compare `jq '{SourceRevision, Models}' results/live.json` with the digest and revision in the [evidence notes](docs/evidence/README.md). Tags can change, so differing digests identify different model artifacts.

The `LivePreference` section asks the same question before and after correcting the stored alert destination. Each checkpoint labels five candidates, records up to three returned IDs, and includes the selected context and generated answer. These synthetic cases are for inspecting model behavior and ranking.

The fixture covers an early constraint, an updated preference, a later session, and a question with no known answer. It uses synthetic data, fixed vectors in default mode, and an illustrative summary. It uses Agent Framework's experimental truncation API with the fixture's conversation roles to select recent entries. The replay fixtures do not exercise tool-call boundaries, although separate tests check the framework's grouping behavior. The results show exact-string context inclusion, not semantic retrieval accuracy or answer correctness. The code is not a multi-user production service. When the runner supplies the SQLite store, it reserves each collection-wide point ID for an owner. Direct Qdrant clients and `MemoryStore` instances constructed without the SQLite store bypass this reservation, and the sample does not authenticate callers.

The replay persists synthetic session events and summaries in SQLite alongside the output file. Set `SESSION_DB` to choose another SQLite path. Summary writes use a version check, and editing or deleting a source event invalidates a dependent summary. A forget operation atomically removes the event and its derived summary, records a tombstone and queues the Qdrant deletion in SQLite. If Qdrant is unavailable, the deletion remains pending and searches for that owner and collection fail until a retry succeeds. The runner retries pending deletions on startup. Tests exercise a simulated failure and reopen the SQLite database before recovery.

For reduced-context policies, the runner includes the prompt, question, framing allowance, and selected text in a deliberately conservative UTF-8 byte estimate. The chat client separately sets a 128-token output limit. The estimate is not a model tokenizer and does not prove a provider request fits its context window. The full-history baseline intentionally bypasses the demonstration limit. Actual provider-reported usage is recorded separately when available.

Memory writes use Qdrant 1.20's conditional insert/update modes and an expected revision. A stable operation ID and content fingerprint make retrying the same write safe. Callers must retain the same operation ID and exact inputs across retries, including a process restart. A successful write returns the new revision. The store checks the saved operation and revision after the write. A competing later update can make that verification return a conflict even if the earlier operation briefly succeeded, so callers should re-read and reconcile ambiguous outcomes. Legacy points without a revision can be corrected with expected revision zero. Qdrant introduced update-only mode in 1.17. This companion is tested with 1.20.2.

SQLite and Qdrant are separate services, and the coordinator does not make their operations a single distributed transaction. The caller supplies the event-to-memory mapping and must establish that it is correct before requesting deletion. The prototype does not provide an authentication system, serialize searches against concurrent forget operations, automatically update Qdrant memories after a source correction, or erase backups and caches. A write racing a forget can reach Qdrant after deletion and remain there if the writer stops before its final tombstone check. Guarded reads hide that point, but physical deletion requires recoverable write coordination. The replay deletes a single event, and an assistant paraphrase of the constraint remains in another event. Its synthetic output and console logs also retain pre-deletion content. A production retention design must address these boundaries. Existing Qdrant volumes from older versions need a supported, backed-up upgrade path before reuse.

For a manual restart check, start a dedicated Qdrant instance with gRPC exposed on localhost port 6334 and a persistent storage mount. Use a unique collection name beginning with `restart_test_` in both commands:

```sh
dotnet run -- restart-write restart_test_example
# Restart that dedicated Qdrant instance.
dotnet run -- restart-read restart_test_example
```

The read command verifies the record and deletes the named test collection after a successful check.

To check that forgotten content stays absent after a restart, use a new dedicated SQLite file and a unique collection name beginning with `forget_test_`:

```sh
SESSION_DB=/tmp/agent-memory-forget-check.db dotnet run -- forget-write forget_test_example
# Restart the dedicated Qdrant instance.
SESSION_DB=/tmp/agent-memory-forget-check.db dotnet run -- forget-read forget_test_example
```

The second command reopens SQLite, rebuilds a summary from the remaining event, checks Qdrant, and removes the test collection. It leaves the probe database for inspection.

To exercise recovery from a simulated failure, use a different new database and collection. The first command leaves a pending deletion and verifies that search is blocked. After restarting the dedicated Qdrant instance, the second command runs in a fresh process, retries the deletion, and performs the same absence and summary checks.

```sh
SESSION_DB=/tmp/agent-memory-pending-check.db dotnet run -- forget-fail forget_test_pending
# Restart the dedicated Qdrant instance.
SESSION_DB=/tmp/agent-memory-pending-check.db dotnet run -- forget-recover forget_test_pending
```

A legacy reservation conflict fails closed. To repair a reservation left under the wrong owner, stop all writers and deletion recovery processes and back up SQLite and Qdrant. With a trusted administrative client, inspect the exact Qdrant point and confirm its owner, then inspect `memory_owners` in SQLite for the exact collection and ID. If the point exists and its owner is confirmed, use a parameterized SQLite transaction to update the owner only where the collection, ID and observed incorrect owner all match. Verify that exactly one row changed and re-read both stores before restarting writers. If the point is missing, ownership is disputed, or direct Qdrant writers cannot be stopped, investigate before changing the reservation. This is an offline repair for the demo.
