# Agent memory in .NET

A support assistant is told to leave the production database running. A few turns later, can it still recall that instruction? This .NET 10 demo replays the same conversations with four ways of choosing what the assistant sees.

| Strategy | What goes into the request |
| --- | --- |
| Full history | Every message in the current conversation |
| Recent window | Only the newest messages selected by the compaction strategy |
| Summary + window | A summary of earlier messages alongside the recent ones |
| Summary + window + retrieval | The same summary and window, plus memories found in Qdrant that fit the input budget |

## Try it with Docker

Clone this repo, then run this from the repo directory. You only need Docker with Compose.

```sh
docker compose run --rm --build replay
```

Open `results/replay.json`. The default run uses real Qdrant, fixed vectors and scripted answers. It needs no model downloads or API keys.

In `Results`, find the four rows with `Case` set to `constraint`. Compare `Context` for `full` and `window` to see where the database instruction drops out. Then compare `summary` and `retrieval` to see what Qdrant adds to the same recap. In `ExperimentChecks.Budget`, compare `RetrievedIds` with `IncludedIds` to see a retrieved record that didn’t fit.

The code behind those rows is in [Replay.RunAsync](Replay.cs). The [preference experiment](ExperimentChecks.cs) uses the same runner to ask where alerts should go before and after a correction.

## Try it with a local model

Ollama generates the summaries, embeddings and answers in this run. The first run downloads two models.

```sh
docker compose --profile live up -d ollama
docker compose --profile live exec ollama ollama pull qwen2.5:3b
docker compose --profile live exec ollama ollama pull nomic-embed-text
REPLAY_SOURCE_REVISION="$(git rev-parse HEAD)" docker compose --profile live run --rm --build live-replay
```

Open `results/live.json` and look for `LivePreference`. The runner asks where alerts should go, corrects the stored preference, then asks again. You can inspect what ranked, what made it into the request, and what the model answered. To repeat a published run, start from a clean checkout and compare the recorded source revision and model digests. [Recorded runs and model digests](docs/evidence/README.md)

Stop the containers with `docker compose --profile live down`. Compose keeps the downloaded models for next time.

## Go deeper

- **Run the tests with the .NET 10 SDK.** Use `dotnet test tests/tests.csproj --filter 'Category!=Integration'` for unit tests. For integration tests, set `QDRANT_TEST_HOST` to a Qdrant instance reachable on gRPC port 6334 and use `--filter 'Category=Integration'`.
- **Use Ollama from the host.** Set `OLLAMA_URL` and `QDRANT_HOST` as needed, then run `dotnet run -- replay results.json --live`. Set `REPLAY_SOURCE_REVISION` as above to record the revision.
- **See what “forget” removes.** The replay deletes one event and its linked memory. Another message still paraphrases the fact, and the synthetic report preserves earlier context and answers. See the [storage and recovery guide](docs/storage-and-recovery.md) for restart probes, failure recovery and the demo’s production boundaries.
