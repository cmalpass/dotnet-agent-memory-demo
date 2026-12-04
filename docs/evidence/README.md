# Recorded runs

The local run was executed with `dotnet run -- replay /tmp/agent-memory-live-v2.json --live` on December 3, 2026. Qdrant ran in Docker using `qdrant/qdrant:v1.15.5` (image digest `sha256:0fb8897412abc81d1c0430a899b9a81eb8328aa634e7242d1bc804c1fe8fe863`). Ollama 0.12.11 ran in a CPU container on an Apple M4 Pro host with 24 GiB RAM and 12 logical CPUs. Model digests were `qwen2.5:3b` `357c53fb659c5076de1d65ccb0b397446227b71a42be9d1603d46168015c9e4b` and `nomic-embed-text:latest` `0a109f422b47e3a30ba2b10eca18548e944e8a23073ee3f3e947efcf3c45e59f`. Temperature was zero. The first request includes model loading, and other effects affect timings. This is a single exploratory run.

The fixture file is from an earlier version of the scenario whose cross-session record omitted the word deployment. It uses fixed vectors and no model-generated answer, so it does not show semantic model quality. Its output predates the addition of fixture answers and should not be used to reproduce current output.

`FactPresent` is an exact substring check. A paraphrase can preserve the meaning while producing false. The retrieval records include an unrelated same-user document, and a different user's record is excluded by the query. The small set is illustrative and does not provide a representative benchmark.

The IChatClient run uses OllamaSharp 5.5.2 (`local-ichatclient-2026-12-03.json`). The earlier local repeat used the native HTTP chat adapter (`local-repeat-2026-12-03.json`). Outputs are retained separately because adapters and application revisions changed. Token usage comes from the provider where present.

`roles-run-1.json` and `roles-run-2.json` are paired runs using the Agent Framework compaction path and OllamaSharp's IChatClient adapter. They were run sequentially with the same model digests and fixture configuration. The runner flattens selected messages to text for the prompt. These results precede the addition of per-case summarization and embedding timing fields.

`compose-live-three-cases.json` was produced by the Compose-managed Ollama and Qdrant services using the role-aware runner before the no-answer case was added. Models were copied from the local Ollama container into the Compose volume before the run. The recorded elapsed times depend on local container load.

`compose-live-four-cases.json` was produced with the documented live Compose profile at source commit `0dafcb1`, using the same model digests. The additional unknown-approval case had no relevant stored fact. The runner included an unrelated same-user printer record in the retrieval context. The model did not name an approver, though its answers sometimes inferred details not established by the fixture. Summary and embedding preparation timings are repeated on each policy row and describe shared preparation, not separate calls per row.

`compose-metrics-four-cases.json` records a repeated four-case live Compose run at source commit `0dffde9`, with the same model digests. The runner reports per-case labeled retrieval precision, recall and false-positive counts. Each answerable query has one labeled relevant record and one distractor. The no-answer query has no relevant record, so recall is null.

Earlier runs' `EmbeddingMilliseconds` covers the relevant-memory and query embeddings only. Their separately generated distractor embedding was not timed. Later source revisions also time that call. Embedding token usage was unavailable in these records.

`compose-lifecycle-four-cases.json` was run through the live Compose profile at code commit `ec1fc45` with the same model and image digests. It includes the labeled retrieval metrics and the SQLite/Qdrant forget check. Preparation timing is shared between paired policies and must not be summed across rows.

`compose-budget-lifecycle.json` was run using the live Compose profile at code commit `62e6562`. It records the byte-based input estimate, provider-reported input/output counts, labeled retrieval metrics, and the runner's cross-store forget verification. A separate manual probe simulated a deletion failure, restarted Qdrant, and recovered pending work in a fresh process before rebuilding the remaining summary. The estimator is not the Qwen tokenizer and can substantially overestimate input, as the per-case values show.

`qdrant120-live.json` records the four-case host-run replay at code commit `4e05c28`, using Qdrant 1.20.2 and the previously listed Ollama model digests. It captures provider-reported embedding input tokens and call counts as well as the cross-store forget check. Counts and preparation times are repeated on each policy row and must be counted once per case.
