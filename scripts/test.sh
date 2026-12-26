#!/usr/bin/env bash
# Compila e executa os testes unitarios do monorepo usando um diretorio de
# artefatos em tmpfs.
#
# Por que tmpfs? O volume do repositorio pode estar em um sistema de arquivos
# (NTFS/FUSE) que nao suporta mmap; o testhost do .NET depende de mmap para
# carregar assemblies e o runtimeconfig, o que faz `dotnet test` abortar com
# "Failed to parse file ... Invalid runtimeconfig.json". Usar UseArtifactsOutput
# direciona bin/obj para um tmpfs, contornando o problema de forma limpa.
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${1:-Release}"
ARTIFACTS_ROOT="${ARTIFACTS_ROOT:-${TMPDIR:-/tmp}/ledger-artifacts}"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "ERRO: dotnet nao encontrado no PATH. Instale o SDK .NET 10 e tente novamente." >&2
  exit 1
fi

cd "$ROOT_DIR"

echo "==> Restaurando a solucao (feed local-nuget) com artefatos em $ARTIFACTS_ROOT"
dotnet restore Ledger.sln -p:UseArtifactsOutput=true -p:ArtifactsPath="$ARTIFACTS_ROOT"

echo "==> Executando testes unitarios (config $CONFIG)"
dotnet test tests/Ledger.UnitTests/Ledger.UnitTests.csproj \
  -c "$CONFIG" --no-restore \
  -p:UseArtifactsOutput=true -p:ArtifactsPath="$ARTIFACTS_ROOT"
