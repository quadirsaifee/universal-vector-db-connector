# Universal Vector DB Connector

**One set of actions for vector databases**, built as an
[OutSystems Developer Cloud (ODC)](https://www.outsystems.com/developer-cloud/) external library.
It also works as a plain .NET 10 library.

> **Status: Preview (0.3.0, in development).** Implemented providers: **Qdrant** (Qdrant Cloud or self-hosted),
> **Pinecone** (serverless, REST API `2026-07`) and **pgvector** (any PostgreSQL with the pgvector extension, e.g.
> Supabase, Neon, Azure, AWS RDS or self-hosted). Azure AI Search, Weaviate, Milvus/Zilliz, Elasticsearch,
> MongoDB Atlas Vector Search and Redis are planned.

## Why

ODC's existing vector-DB assets each target a single vendor. This library gives ODC apps one action set
(collections, upsert, filtered similarity search, fetch, count, delete), so moving to another provider
means changing configuration, not code. See [docs/architecture.md](docs/architecture.md) for the design.

## Features

- **14 actions:** `TestConnection`, `GetCapabilities`, `CreateCollection`, `DeleteCollection`, `ListCollections`,
  `CollectionExists`, `Upsert`, `Query`, `Fetch`, `Delete`, `DeleteByFilter`, `Count`, `EncodeVector`, `DecodeVector`
- **Portable filter language**, translated for each provider:
  `{"category":"invoice","year":{"$gte":2024}}`, with `$eq $ne $gt $gte $lt $lte $in $nin $exists $and $or $not`
- **Errors as data:** every action returns a `VdbStatus` (`Success`, `ErrorCode` such as `Unauthorized`,
  `NotFound`, `AlreadyExists` or `RateLimited`, `ErrorMessage`, `ProviderHttpStatus`, `RetryAfterMs`)
- **Built for ODC's limits** (95 s per call, 5.5 MB payload): a per-call time budget that covers retries,
  and `VectorBase64`, which sends vectors about 5× smaller than lists of decimals
- **Namespaces**, **automatic ID mapping** (any text can be an ID; Qdrant gets a stable UUIDv5, and Pinecone
  gets one when the ID isn't ASCII or is over 512 characters),
  **score normalization** (`Similarity` from 0 to 1), and **API keys never logged**

## Use it in OutSystems (ODC)

1. Install **Universal Vector DB Connector** from Forge, or build the ZIP yourself (see [Build](#build)) and
   upload it in ODC Portal → External logic. Then publish it **and release it**.
2. In your app, add the dependency and two Settings, for example `VdbEndpoint` and `VdbApiKey` (mark the key **secret**).
3. From a **server action**, build a `VdbConnection` and call the actions. Always check `Status.Success`.

| Provider | `Provider` | `Endpoint` | `ApiKey` |
|---|---|---|---|
| Qdrant | `qdrant` | Your cluster URL, e.g. `https://xyz.cloud.qdrant.io:6333` | Cluster API key |
| Pinecone | `pinecone` | `https://api.pinecone.io` | Project API key |
| pgvector | `pgvector` | `postgresql://USER@HOST:5432/DATABASE` (no password in it) | Database password |

### Pinecone notes

- **Collections are Pinecone indexes.** Names must be lowercase letters, digits or `-` (1-45 characters).
  `CreateCollection` creates a serverless index on `aws` / `us-east-1` (the free Starter plan's region) and waits
  until it is ready. Choose another location with `OptionsJson`, e.g. `{"cloud":"gcp","region":"us-central1"}`,
  and add `"deletionProtection":true` to protect it.
- **Every metadata field is filterable automatically**, so `MetadataIndexesJson` is only checked, not needed.
- **Metadata values** can be text, numbers, true/false or lists of text. Nested objects aren't allowed, and
  `null` values are left out.
- **Range filters** (`$gt` `$gte` `$lt` `$lte`) only compare numbers. Store dates as numbers, e.g. Unix seconds.
- **Namespaces:** Pinecone works in one namespace at a time. An empty `Namespace` means the default namespace
  for `Query`, `Fetch`, `Delete` and `DeleteByFilter` (Qdrant uses the whole collection). `Count` without a
  namespace returns the total across all namespaces.
- **`Count` with a filter returns `Unsupported`**, because Pinecone serverless indexes can't count by filter.
- **Eventual consistency:** new or deleted records can take a few seconds to show up in `Query` and `Count`.

### pgvector notes

- **Works from ODC with no extra setup:** external libraries can connect straight to a hosted PostgreSQL over the
  internet (checked from a real ODC tenant in November 2026). If your database only accepts allow-listed IP
  addresses, remember that ODC connects from shared cloud addresses: use ODC's **Private Gateway** instead.
- **Connection:** `Endpoint` is `postgresql://USER@HOST:PORT/DATABASE`, and the password goes in `ApiKey` (a secret
  Setting), never in the Endpoint. `Database` is the **schema** for collection tables (default `public`).
  Connections are encrypted (`sslMode` `require` by default; use `{"sslMode":"verify-full"}` in `OptionsJson` for
  certificate checks). Unencrypted connections are only allowed to `localhost` or with `{"allowInsecure":true}`.
- **The pgvector extension must be enabled.** `CreateCollection` runs `CREATE EXTENSION IF NOT EXISTS vector`
  when it can. If your user isn't allowed to, enable it once yourself (Supabase: Database → Extensions → `vector`).
- **Each collection is a table** with an HNSW vector index, a GIN index on the metadata and an index on the
  namespace. Names can use letters, digits, `_` or `-` (1-63 characters). The connector marks its tables with a
  table comment and **never changes or drops a table it didn't create**.
- **Filters** run as PostgreSQL jsonpath on the metadata (`jsonb`), so every metadata field is filterable and
  `MetadataIndexesJson` is only checked. Range filters work on numbers **and** text, so ISO dates such as
  `{"date":{"$gte":"2024-01-01"}}` work. A field holding a different type than the filter value doesn't match.
- **Namespaces** work like Qdrant: an empty `Namespace` means the whole collection, and an id is unique across
  the collection. `Count` supports filters.
- **Scores:** cosine returns the cosine similarity, euclidean the distance, and dot the inner product.
  `Similarity` is normalized from 0 to 1 as for the other providers.
- **Large vectors:** pgvector's HNSW index supports up to 2,000 dimensions. Collections with more (up to 16,000,
  e.g. 3,072 for OpenAI `text-embedding-3-large`) work, but search reads every row, which is fine for a few
  hundred thousand records.
- **Record ids** can be any text up to 2,000 bytes. Text and metadata can't contain NUL characters.
- **Connection poolers** (e.g. Supabase's Supavisor on port 6543) work: the connector doesn't use prepared
  statements or server-side type lookups.

## Use it as a .NET library

The project targets **.NET 10** and has no ODC runtime dependency. The OutSystems SDK package only
contributes attributes. Reference the project (a NuGet package is planned):

```bash
dotnet add reference path/to/src/UniversalVectorDBConnector/UniversalVectorDBConnector.csproj
```

```csharp
using UniversalVectorDBConnector;

var vdb  = new VectorDBConnector();
var conn = new VdbConnection
{
    Provider = "qdrant",
    Endpoint = "https://YOUR-CLUSTER.cloud.qdrant.io:6333",
    ApiKey   = Environment.GetEnvironmentVariable("QDRANT_API_KEY") ?? "",
};

vdb.CreateCollection(conn, new VdbCollectionSpec
{
    Name = "docs", Dimension = 3, Metric = "cosine",
    MetadataIndexesJson = "{\"category\":\"keyword\"}",
}, out var status);

vdb.Upsert(conn, "docs", new[]
{
    new VdbRecord { Id = "doc-1", Vector = new[] { 0.9m, 0.1m, 0.0m }, Text = "Invoice guide",
                    MetadataJson = "{\"category\":\"invoice\"}" },
}, out status, out var upserted);

vdb.Query(conn, new VdbQuery
{
    Collection = "docs", Vector = new[] { 1m, 0m, 0m }, TopK = 5,
    FilterJson = "{\"category\":\"invoice\"}",
}, out status, out var matches);

if (!status.Success) Console.WriteLine($"{status.ErrorCode}: {status.ErrorMessage}");
foreach (var m in matches) Console.WriteLine($"{m.Id}  {m.Similarity:P0}  {m.Text}");
```

The current API is **synchronous with `out` parameters**, because that's what ODC external libraries
require. A modern async `IVectorStore` API for .NET apps is on the roadmap. If you only need .NET,
also look at Microsoft's
[`Microsoft.Extensions.VectorData`](https://learn.microsoft.com/dotnet/ai/vector-stores/overview)
abstractions. This project's focus is ODC.

## Build

Requires the .NET 10 SDK, plus Docker for the live tests.

```bash
dotnet build UniversalVectorDBConnector.slnx
dotnet test UniversalVectorDBConnector.slnx
```

If Windows **Smart App Control** blocks the test DLLs ("An Application Control policy has blocked this file"),
run the tests in a Linux container instead. Live-test settings are passed through from your environment:

```bat
scripts\test-in-docker.cmd
scripts\test-in-docker.cmd *PgvectorLiveTests
```

Live tests against a real Qdrant are skipped unless `QDRANT_URL` is set:

```bash
docker run -d --name uvdb-qdrant -p 6333:6333 -e QDRANT__SERVICE__API_KEY=local-test-key qdrant/qdrant
QDRANT_URL=http://localhost:6333 QDRANT_API_KEY=local-test-key dotnet test UniversalVectorDBConnector.slnx
```

Pinecone is covered offline by an in-memory fake of its REST API (`FakePinecone.cs`). Live tests against real
Pinecone are skipped unless `PINECONE_API_KEY` is set. They create and delete one temporary serverless index,
which the free Starter plan allows:

```bash
PINECONE_API_KEY=your-key dotnet test UniversalVectorDBConnector.slnx
```

pgvector live tests run against any PostgreSQL with pgvector and are skipped unless `PGVECTOR_URL` is set.
A local container is the quickest (it has no SSL, which is allowed for `localhost`):

```bash
docker run -d --name uvdb-pgvector -p 5433:5432 -e POSTGRES_PASSWORD=local-test-pass -e POSTGRES_DB=uvdb pgvector/pgvector:pg17
PGVECTOR_URL=postgresql://postgres@localhost:5433/uvdb PGVECTOR_PASSWORD=local-test-pass PGVECTOR_OPTIONS='{"sslMode":"disable"}' dotnet test UniversalVectorDBConnector.slnx
```

**ODC upload package** (contents of the publish folder, zipped at the root):

```bash
dotnet publish src/UniversalVectorDBConnector/UniversalVectorDBConnector.csproj -c Release -r linux-x64 --self-contained false
# zip the contents of src/UniversalVectorDBConnector/bin/Release/net10.0/linux-x64/publish/
```

## Project layout

```
src/UniversalVectorDBConnector/        external library (net10.0)
  Interfaces/                          [OSInterface] — the 14 ODC actions
  Implementations/VectorDBConnector.cs dispatcher: validation, adapter choice, errors → VdbStatus
  Structures/                          [OSStructure] types (VdbConnection, VdbRecord, VdbQuery, …)
  Adapters/Qdrant/                     Qdrant REST adapter + filter translator
  Adapters/Pinecone/                   Pinecone REST adapter (API 2026-07) + filter translator
  Adapters/Pgvector/                   PostgreSQL + pgvector adapter (Npgsql) + jsonpath filter translator
  Core/                                HTTP + retries/time budget, ID mapping, vector codec
src/UniversalVectorDBConnector.UnitTests/  xUnit v3: unit tests, fake Pinecone, live Qdrant/Pinecone/pgvector tests
docs/                                  architecture and Forge listing
```

## Roadmap

- 0.2 (released): Pinecone
- 0.3: pgvector (done)
- 0.4: Azure AI Search; logging; optional LangChain-compatible payload layout
  (`page_content` + `metadata`), so ODC apps and LangChain/LangGraph agents can share collections
- Later: Weaviate, Milvus/Zilliz, Elasticsearch, MongoDB Atlas, Redis; hybrid and text search;
  async .NET API + NuGet package

## License

[BSD-3-Clause](LICENSE)
