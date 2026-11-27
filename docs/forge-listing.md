# Forge listing — UniversalVectorDBConnector 0.3.0 (Preview)

Copy each section into the matching step of **ODC Portal → Forge → Submit to Forge** (new version of the existing asset).
Asset: `UniversalVectorDBConnector` (External Library), version **0.3.0**.

**Verified 2026-11-27 (local):** 63 tests: unit tests, an offline fake of the Pinecone API, live Qdrant, live pgvector
(PostgreSQL 17 + pgvector 0.8.7 in Docker, and a hosted Supabase project through its session pooler with SSL).
Pinecone was verified live for 0.2.0 and its code is unchanged.
**ODC connectivity, verified 2026-11-27:** a probe library running in ODC connected directly to a public PostgreSQL
(TCP and login) and to Supabase's pooler ports, so pgvector needs no Private Gateway for internet-hosted databases.
**ODC smoke test (0.3.0), passed 2026-11-27:** the demo app, running on the released 0.3.0 library, connected to a hosted Supabase PostgreSQL (pgvector) through its session pooler, created the collection, upserted 12 records, and Count showed 12.
0.2.0 was verified on 2026-10-23 from the demo app against Pinecone, and 0.1.0 on 2026-10-21 against Qdrant Cloud.

---

## Name
Universal Vector DB Connector

## Short description (one line)
One set of ODC actions for vector databases: collections, upsert, filtered similarity search, fetch, count and delete. Preview: Qdrant, Pinecone and pgvector today.

## Library type
External library (C# / .NET 10)

## Description (paste this into the wizard; 979 characters, limit 1000)

```
PREVIEW / WORK IN PROGRESS. Version 0.3 supports Qdrant (Cloud or self-hosted), Pinecone (serverless) and pgvector (PostgreSQL: Supabase, Neon, Azure, AWS or self-hosted). Azure AI Search, Weaviate, Milvus, Elasticsearch, MongoDB Atlas and Redis are planned.

One set of ODC actions for vector databases, so you can build RAG, semantic search and "more like this" features without custom integration code. Switching provider is a configuration change, not a rewrite.

Actions: TestConnection, CreateCollection, DeleteCollection, ListCollections, CollectionExists, Upsert, Query (similarity search with metadata filters), Fetch, Delete, DeleteByFilter, Count.

Highlights:
- One portable filter syntax, e.g. {"category":"invoice","year":{"$gte":2024}}
- Errors returned as a VdbStatus instead of exceptions
- Built for ODC limits: time budget with retries, compact base64 vectors
- Namespaces, automatic ID mapping, API keys never logged

Bring your own embeddings from any model.
```

## What's new in 0.3.0 (release notes)

```
New provider: pgvector (PostgreSQL with the pgvector extension), e.g. Supabase, Neon, Azure, AWS RDS or self-hosted. Set Provider = "pgvector", Endpoint = "postgresql://USER@HOST:5432/DATABASE" and put the database password in ApiKey.
- Works from ODC with no Private Gateway for internet-hosted databases; connections are encrypted by default.
- CreateCollection creates a table with a fast vector index (HNSW) and enables the vector extension when allowed.
- Filters support number and date ranges (ISO dates as text), lists, $not, and Count with a filter.
- Searches return the full TopK (up to 1000), even with a filter.
- The connector never changes or drops tables it did not create.
No changes to existing actions or structures; Qdrant and Pinecone apps keep working as before.
```

## Long description (reference only; too long for the wizard's Description field)

**Preview / work in progress.** Version 0.3 supports **Qdrant** (Qdrant Cloud or self-hosted), **Pinecone** (serverless) and **pgvector** (PostgreSQL with the pgvector extension: Supabase, Neon, Azure, AWS RDS or self-hosted). Azure AI Search, Weaviate, Milvus/Zilliz, Elasticsearch, MongoDB Atlas Vector Search and Redis are planned.

Build RAG, semantic search and "more like this" features in ODC without writing integration code for each vector database. Every action takes a `VdbConnection` (provider, endpoint, API key), so switching provider later is a configuration change, not a rewrite.

**What you get**
- **Collections:** CreateCollection (dimension, metric, metadata indexes), DeleteCollection, ListCollections, CollectionExists
- **Records:** Upsert (auto-batched), Fetch, Delete, DeleteByFilter, Count
- **Search:** Query, a similarity search with metadata filters, namespaces, Top K and a minimum score
- **Helpers:** TestConnection, GetCapabilities, EncodeVector / DecodeVector

**Built for ODC**
- **One portable filter language** for every provider, e.g. `{"category":"invoice","year":{"$gte":2024}}` (`$eq $ne $gt $gte $lt $lte $in $nin $exists $and $or $not`)
- **Errors as data:** every action returns a `VdbStatus` (Success, ErrorCode such as `Unauthorized`, `NotFound` or `RateLimited`, plus a message) instead of throwing
- **Stays inside ODC limits:** each call has a time budget (default 30 s, max 85 s) that covers its retries, and `VectorBase64` sends vectors about 5× smaller than decimal lists
- **Any text can be a record ID:** IDs are mapped to each provider's format automatically
- **Namespaces** keep several tenants or datasets in one collection
- **Secrets stay secret:** API keys and passwords are never logged

**Bring your own vectors.** Use any embedding model (ODC AI model connections, OpenAI, Cohere and so on) and pass the numbers in. Pair it with the Forge *ODC Chunking Library* to split documents first.

## Limitations (0.3 Preview)
- Implemented providers: `qdrant`, `pinecone` and `pgvector`. Other providers return `Unsupported` with the message "planned for a later version".
- No hybrid (keyword + vector) search and no server-side embedding yet.
- Qdrant collections with several named vectors use the first one.
- Pinecone:
  - Index names must be lowercase letters, digits or `-`.
  - Metadata must be flat (text, numbers, true/false, lists of text).
  - Range filters compare numbers only (store dates as numbers).
  - An empty Namespace means the default namespace.
  - `Count` with a filter returns `Unsupported`.
  - New records can take a few seconds to appear in searches.
- pgvector:
  - The `vector` extension must be enabled (CreateCollection tries; otherwise enable it once in your provider's dashboard).
  - Collections are tables; names use letters, digits, `_` or `-` (up to 63 characters).
  - Above 2,000 dimensions, search is exact (no vector index), which is fine for a few hundred thousand records.
  - Databases that only accept allow-listed IP addresses need ODC's Private Gateway, because ODC connects from shared cloud addresses.
- No logging to ODC Portal yet; check `VdbStatus` for errors.
- The database must be reachable from ODC over the internet (or through the Private Gateway). A database running on your own PC is not reachable.

## Documentation

**Quick start: Qdrant Cloud (about 5 minutes)**
1. Create a free cluster at cloud.qdrant.io and copy its URL (add `:6333` if it has no port) and an API key.
2. In your app, add two Settings: `VdbEndpoint` (Text) and `VdbApiKey` (Text, **secret**), and set their values in ODC Portal.
3. Add the **UniversalVectorDBConnector** dependency.
4. Build a `VdbConnection`: Provider = `"qdrant"`, Endpoint = `Settings.VdbEndpoint`, ApiKey = `Settings.VdbApiKey`.
5. Call `TestConnection` and check `Status.Success`.
6. `CreateCollection` with Spec: Name `"docs"`, Dimension = your embedding size (e.g. 1536), Metric `"cosine"`, MetadataIndexesJson `{"category":"keyword"}`.
7. `Upsert` a list of `VdbRecord` (Id, Vector or VectorBase64, Text, MetadataJson).
8. `Query` with a `VdbQuery` (Collection, Vector, TopK, FilterJson) and read `Matches` (Id, Score, Similarity 0-1, Text, MetadataJson).

**Quick start: Pinecone (about 5 minutes)**
1. Sign up at app.pinecone.io (the free Starter plan works) and create an API key under **API Keys**.
2. Set the Settings: `VdbEndpoint` = `https://api.pinecone.io`, `VdbApiKey` = your key (**secret**).
3. Build a `VdbConnection` with Provider = `"pinecone"` and call `TestConnection`.
4. `CreateCollection` with a lowercase name such as `"docs"`, your embedding Dimension and Metric `"cosine"`. It waits until the index is ready. For another location, set OptionsJson to e.g. `{"cloud":"gcp","region":"us-central1"}`.
5. `Upsert`, `Query`, `Fetch`, `Delete` and `Count` work as in the Qdrant quick start. No metadata indexes are needed: Pinecone indexes every field.

**Quick start: pgvector on Supabase (about 10 minutes)**
1. Create a free project at supabase.com and enable the `vector` extension (Database → Extensions).
2. Click **Connect → Direct → Session pooler** and copy the URI. Remove the `:[YOUR-PASSWORD]` part, so it looks like `postgresql://postgres.PROJECTREF@aws-1-REGION.pooler.supabase.com:5432/postgres`. Use the exact host Supabase shows.
3. Set the Settings: `VdbEndpoint` = that URI, `VdbApiKey` = the database password (**secret**).
4. Build a `VdbConnection` with Provider = `"pgvector"` and call `TestConnection`. It shows the PostgreSQL and pgvector versions.
5. `CreateCollection`, `Upsert`, `Query`, `Fetch`, `Delete` and `Count` work as in the Qdrant quick start. Other PostgreSQL hosts work the same way: `postgresql://USER@HOST:5432/DATABASE`, password in ApiKey.

**Best practices**
- Call the library only from **server actions**, and never pass the API key or password to the client.
- Always check `Status.Success`; on `RateLimited`, wait `Status.RetryAfterMs` before retrying.
- Keep each Upsert under about 5 MB (ODC payload limit). With 1536-dimension vectors that's about 150 records as decimal lists, or about 600 as `VectorBase64`.
- Qdrant: index the metadata fields you filter on (`MetadataIndexesJson`); Qdrant Cloud may require it.
- Use `GetCapabilities(Provider)` to check what a provider supports before calling an action.
- Keys starting with `_` in MetadataJson are reserved by the connector.

## License
BSD-3-Clause (chosen by Abdul 2026-10-21; full text in the repository's `LICENSE` file)

## Images
- Icon: embedded in the library (still the placeholder; a real icon is planned).
- Screenshots: the demo app's **Overview** screen connected to each provider (Qdrant, Pinecone, pgvector) with Records: 12.
- More screenshots (Search, Documents) to follow with the rest of the demo app.

## Team / contact
Abdul *(fill in the contact details in the wizard)*
