# Agent memory companion (work in progress)

A .NET 10 prototype exploring conversation windows and retrieval with Qdrant. This repository is under development and its current output is not an evaluation of model answer quality.

Run `docker compose run --build replay` to start Qdrant and save a deterministic context inspection to `results/replay.json`. Run `dotnet test tests/tests.csproj --filter 'Category!=Integration'` for unit checks. Set `QDRANT_TEST_HOST` and run `dotnet test tests/tests.csproj --filter 'Category=Integration'` to execute the integration check against a Qdrant gRPC endpoint on port 6334.

The optional prototype `dotnet run -- replay results.json --live` calls an Ollama endpoint at `OLLAMA_URL` (default `http://localhost:11434/`) using `qwen2.5:3b` and `nomic-embed-text`, and Qdrant on `QDRANT_HOST`. This path requires both services and models provisioned in advance. To run through Compose:

```sh
docker compose --profile live up -d ollama
docker compose exec ollama ollama pull qwen2.5:3b
docker compose exec ollama ollama pull nomic-embed-text
docker compose --profile live run --build live-replay
```

The fixture covers an early constraint, an updated preference, a later session, and a question with no known answer. It uses synthetic data, fixed vectors in default mode, and an illustrative summary. It uses Agent Framework's experimental truncation API with the fixture's conversation roles to select recent entries. The replay fixtures do not exercise tool-call boundaries, although separate tests check the framework's grouping behavior. The results show exact-string context inclusion, not semantic retrieval accuracy or answer correctness. The code is not a multi-user production service. Qdrant point IDs are collection-wide and the sample does not authenticate callers or prevent one owner from upserting an ID already used by another owner.

For a manual restart check, start a dedicated Qdrant instance with gRPC exposed on localhost port 6334 and a persistent storage mount. Use a unique collection name beginning with `restart_test_` in both commands:

```sh
dotnet run -- restart-write restart_test_example
# Restart that dedicated Qdrant instance.
dotnet run -- restart-read restart_test_example
```

The read command verifies the record and deletes the named test collection after a successful check.
