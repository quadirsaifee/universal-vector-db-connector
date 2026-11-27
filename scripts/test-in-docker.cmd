@echo off
rem Runs the tests in a Linux .NET 10 container. Useful on Windows when Smart App Control
rem (or another application control policy) blocks locally built test DLLs.
rem
rem Usage:   scripts\test-in-docker.cmd [test class filter]
rem Example: scripts\test-in-docker.cmd *PgvectorLiveTests
rem
rem Live-test settings are passed through from this window's environment variables:
rem QDRANT_URL, QDRANT_API_KEY, QDRANT_OPTIONS, PINECONE_API_KEY, PGVECTOR_URL, PGVECTOR_PASSWORD, PGVECTOR_OPTIONS, PGVECTOR_SCHEMA.
rem Inside the container, use host.docker.internal instead of localhost for databases on this PC,
rem and set the matching *_OPTIONS to {"allowInsecure":true} for plain-http or non-SSL local databases.
setlocal
pushd "%~dp0.."
set "ROOT=%CD%"
popd
set "UVDB_ARGS="
if not "%~1"=="" set "UVDB_ARGS=-- --filter-class %~1"

docker run --rm -v "%ROOT%:/repo:ro" --add-host host.docker.internal:host-gateway ^
  -e QDRANT_URL -e QDRANT_API_KEY -e QDRANT_OPTIONS -e PINECONE_API_KEY ^
  -e PGVECTOR_URL -e PGVECTOR_PASSWORD -e PGVECTOR_OPTIONS -e PGVECTOR_SCHEMA -e UVDB_ARGS ^
  mcr.microsoft.com/dotnet/sdk:10.0 ^
  bash -c "set -f; mkdir /work && cd /repo && tar --exclude=./.git --exclude='*/bin' --exclude='*/obj' --exclude=./tools --exclude=./dist -cf - . | tar -xf - -C /work && cd /work && dotnet test UniversalVectorDBConnector.slnx -nologo $UVDB_ARGS"
