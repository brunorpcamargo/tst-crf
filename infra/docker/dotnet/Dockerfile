# syntax=docker/dockerfile:1

# Imagem unica para API e workers: o projeto .NET alvo e o assembly de entrada
# sao escolhidos por build args (PROJECT e ASSEMBLY_NAME), configurados por
# servico no compose.yaml.
ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG PROJECT
ARG ASSEMBLY_NAME=Ledger.Api.dll
WORKDIR /src

COPY . .

RUN test -n "$PROJECT" || (echo "ERRO: build arg PROJECT nao informado (caminho do .csproj)" >&2; exit 1)
RUN test -f "$PROJECT" || (echo "ERRO: projeto '$PROJECT' nao encontrado no contexto de build" >&2; exit 1)
# NuGet.Config na raiz aponta apenas para o feed local (local-nuget/), que ja
# contem o Ledger.Contracts e todos os pacotes externos espelhados.
RUN dotnet restore "$PROJECT" --configfile NuGet.Config
RUN dotnet publish "$PROJECT" -c Release -o /app/publish --no-restore /p:UseAppHost=false
RUN test -f "/app/publish/${ASSEMBLY_NAME}" || (echo "ERRO: assembly '/app/publish/${ASSEMBLY_NAME}' nao encontrado; ajuste ASSEMBLY_NAME (AssemblyName do projeto)" >&2; exit 1)

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime
ARG ASSEMBLY_NAME=Ledger.Api.dll
ARG APP_UID=1654
ENV ASSEMBLY_NAME=${ASSEMBLY_NAME}
WORKDIR /app

# curl e usado apenas pelos healthchecks do Docker Compose.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build --chown=${APP_UID}:${APP_UID} /app/publish .

USER ${APP_UID}
EXPOSE 8080 8081 8082 8083

# exec garante que o dotnet seja o PID 1 e receba SIGTERM (shutdown gracioso).
ENTRYPOINT ["sh", "-c", "exec dotnet \"$ASSEMBLY_NAME\" \"$@\"", "--"]
