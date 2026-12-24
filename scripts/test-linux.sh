#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
CONFIGURATION="${CONFIGURATION:-Release}"
ARTIFACTS_DIR="${MORION_LINUX_ARTIFACTS:-/tmp/morion-sqlclient-linux-artifacts}"

mkdir -p "${ARTIFACTS_DIR}"

echo "Building Morion.SqlClient (${CONFIGURATION}) with isolated Linux artifacts at ${ARTIFACTS_DIR}..."
dotnet build "${REPO_ROOT}/src/Morion.SqlClient/Morion.SqlClient.csproj" \
  -c "${CONFIGURATION}" \
  --artifacts-path "${ARTIFACTS_DIR}" \
  --nologo

echo "Running Morion.SqlClient.OrmTests (${CONFIGURATION})..."
dotnet test "${REPO_ROOT}/tests/Morion.SqlClient.OrmTests/Morion.SqlClient.OrmTests.csproj" \
  -c "${CONFIGURATION}" \
  --artifacts-path "${ARTIFACTS_DIR}" \
  --nologo

echo "Running Morion.SqlClient.OracleTests (${CONFIGURATION})..."
dotnet test "${REPO_ROOT}/tests/Morion.SqlClient.OracleTests/Morion.SqlClient.OracleTests.csproj" \
  -c "${CONFIGURATION}" \
  --artifacts-path "${ARTIFACTS_DIR}" \
  --nologo
