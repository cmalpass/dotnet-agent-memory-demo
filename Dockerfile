FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /src
COPY agent-memory-companion.csproj packages.lock.json ./
RUN dotnet restore --locked-mode
COPY Program.cs ExperimentChecks.cs Replay.cs MemoryStore.cs OllamaClient.cs ConversationStore.cs ForgetCoordinator.cs ./
RUN dotnet publish -c Release -o /app --no-restore
FROM mcr.microsoft.com/dotnet/runtime:10.0@sha256:116e9caba2b281671b9157a5ca8d1171ec0868b5cd00272500ab13a6dc384a48
WORKDIR /app
COPY --from=build /app ./
ENTRYPOINT ["dotnet", "agent-memory-companion.dll"]
