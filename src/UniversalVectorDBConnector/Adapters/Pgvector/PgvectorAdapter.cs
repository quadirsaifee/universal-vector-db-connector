using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using UniversalVectorDBConnector.Core;

namespace UniversalVectorDBConnector.Adapters.Pgvector
{
    /// <summary>
    /// PostgreSQL with the pgvector extension, over Npgsql.
    /// Connection.Endpoint is postgresql://user@host:5432/database, ApiKey is the password,
    /// Database is the schema (default "public"). Each collection is a table the connector creates
    /// and marks with a table comment; tables without that mark are never changed or dropped.
    /// </summary>
    internal sealed partial class PgvectorAdapter : IVectorStoreAdapter
    {
        private const int UpsertBatchSize = 500;
        private const int DeleteBatchSize = 1000;
        private const int FetchBatchSize = 1000;
        private const int MaxTopK = 1000;
        private const int MaxIndexedDimension = 2000; // pgvector HNSW limit for the vector type
        private const int MaxIdBytes = 2000;           // stays under PostgreSQL's btree row limit
        private const string Marker = "uvdb";

        // Metric and dimension, cached per database + schema + table.
        private static readonly ConcurrentDictionary<string, (TableInfo Info, DateTime Expires)> InfoCache = new();

        private sealed record TableInfo(string Metric, int Dimension);

        public VdbCapabilities Capabilities => new()
        {
            Provider = "pgvector",
            Implemented = true,
            Namespaces = true,
            MetadataFilters = true,
            DeleteByFilter = true,
            HybridSearch = false,
            MaxTopK = MaxTopK,
        };

        public string TestConnection(CallContext ctx)
        {
            return Run(ctx, conn =>
            {
                using var cmd = Command(ctx, conn,
                    "SELECT current_setting('server_version'), (SELECT extversion FROM pg_extension WHERE extname = 'vector')");
                using var reader = cmd.ExecuteReaderAsync(ctx.Token).GetAwaiter().GetResult();
                reader.Read();
                var version = reader.GetString(0).Split(' ')[0];
                var pgvector = reader.IsDBNull(1) ? "not enabled yet (CreateCollection enables it)" : reader.GetString(1);
                return $"postgresql {version}, pgvector {pgvector}";
            });
        }

        public void CreateCollection(CallContext ctx, VdbCollectionSpec spec)
        {
            var table = CheckName(spec.Name, "Collection name");
            if (spec.Dimension <= 0 || spec.Dimension > 16000)
            {
                throw VdbException.Invalid("Spec.Dimension must be between 1 and 16000 for pgvector.");
            }
            var (metric, opclass) = (spec.Metric ?? "").Trim().ToLowerInvariant() switch
            {
                "" or "cosine" => ("cosine", "vector_cosine_ops"),
                "dot" or "dotproduct" => ("dot", "vector_ip_ops"),
                "euclidean" or "euclid" or "l2" => ("euclidean", "vector_l2_ops"),
                var m => throw VdbException.Invalid($"Spec.Metric '{m}' is not supported. Use cosine, dot or euclidean."),
            };
            // Metadata is indexed as a whole (GIN), so index definitions are only validated.
            ValidateIndexes(spec.MetadataIndexesJson);

            var name = Qualified(ctx, table);
            var comment = new JsonObject { [Marker] = 1, ["metric"] = metric, ["dimension"] = spec.Dimension }.ToJsonString();
            Run(ctx, conn =>
            {
                EnsureExtension(ctx, conn);
                using var tx = conn.BeginTransaction();
                Exec(ctx, conn, $"CREATE TABLE {name} (id text PRIMARY KEY, namespace text NOT NULL DEFAULT '', " +
                    $"embedding vector({spec.Dimension}) NOT NULL, text text NOT NULL DEFAULT '', metadata jsonb NOT NULL DEFAULT '{{}}')");
                Exec(ctx, conn, $"COMMENT ON TABLE {name} IS {QuoteLiteral(comment)}");
                if (spec.Dimension <= MaxIndexedDimension)
                {
                    Exec(ctx, conn, $"CREATE INDEX ON {name} USING hnsw (embedding {opclass})");
                }
                Exec(ctx, conn, $"CREATE INDEX ON {name} USING gin (metadata jsonb_path_ops)");
                Exec(ctx, conn, $"CREATE INDEX ON {name} (namespace)");
                tx.Commit();
                return true;
            });
            InfoCache[CacheKey(ctx, table)] = (new TableInfo(metric, spec.Dimension), DateTime.UtcNow.AddMinutes(5));
        }

        public void DeleteCollection(CallContext ctx, string name)
        {
            var table = CheckName(name, "Collection name");
            Run(ctx, conn =>
            {
                ReadInfo(ctx, conn, table); // refuses tables the connector didn't create
                Exec(ctx, conn, $"DROP TABLE {Qualified(ctx, table)}");
                return true;
            });
            InfoCache.TryRemove(CacheKey(ctx, table), out _);
        }

        public List<string> ListCollections(CallContext ctx)
        {
            return Run(ctx, conn =>
            {
                using var cmd = Command(ctx, conn,
                    "SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
                    "WHERE n.nspname = @schema AND c.relkind IN ('r', 'p') " +
                    "AND obj_description(c.oid, 'pg_class') LIKE '{\"" + Marker + "\":%' ORDER BY 1");
                cmd.Parameters.AddWithValue("schema", Schema(ctx));
                var names = new List<string>();
                using var reader = cmd.ExecuteReaderAsync(ctx.Token).GetAwaiter().GetResult();
                while (reader.Read())
                {
                    names.Add(reader.GetString(0));
                }
                names.Sort(StringComparer.Ordinal);
                return names;
            });
        }

        public bool CollectionExists(CallContext ctx, string name)
        {
            var table = CheckName(name, "Collection name");
            return Run(ctx, conn =>
            {
                try
                {
                    ReadInfo(ctx, conn, table);
                    return true;
                }
                catch (VdbException ex) when (ex.Code == ErrorCodes.NotFound)
                {
                    return false;
                }
            });
        }

        public int Upsert(CallContext ctx, string collection, IReadOnlyList<NormalizedRecord> records, string ns)
        {
            var table = CheckName(collection, "Collection name");
            ns = CheckNamespace(ns);
            foreach (var r in records)
            {
                CheckId(r.Id);
            }
            return Run(ctx, conn =>
            {
                var info = GetInfo(ctx, conn, table);
                if (records.Count > 0 && records[0].Vector.Length != info.Dimension)
                {
                    throw VdbException.Invalid($"Collection '{table}' has {info.Dimension} dimensions; the records have {records[0].Vector.Length}.");
                }
                var sql = $"INSERT INTO {Qualified(ctx, table)} (id, namespace, embedding, text, metadata) " +
                    "SELECT u.id, u.ns, u.emb::vector, u.txt, u.meta::jsonb FROM unnest(@ids, @nss, @embs, @txts, @metas) AS u(id, ns, emb, txt, meta) " +
                    "ON CONFLICT (id) DO UPDATE SET namespace = EXCLUDED.namespace, embedding = EXCLUDED.embedding, " +
                    "text = EXCLUDED.text, metadata = EXCLUDED.metadata";
                int written = 0;
                using var tx = conn.BeginTransaction();
                foreach (var batch in records.Chunk(UpsertBatchSize))
                {
                    using var cmd = Command(ctx, conn, sql);
                    cmd.Parameters.AddWithValue("ids", batch.Select(r => r.Id).ToArray());
                    cmd.Parameters.AddWithValue("nss", batch.Select(_ => ns).ToArray());
                    cmd.Parameters.AddWithValue("embs", batch.Select(r => VectorText(r.Vector)).ToArray());
                    cmd.Parameters.AddWithValue("txts", batch.Select(r => r.Text ?? "").ToArray());
                    cmd.Parameters.AddWithValue("metas", batch.Select(r => r.Metadata.ToJsonString()).ToArray());
                    written += cmd.ExecuteNonQueryAsync(ctx.Token).GetAwaiter().GetResult();
                }
                tx.Commit();
                return written;
            });
        }

        public List<VdbMatch> Query(CallContext ctx, VdbQuery query, float[] vector)
        {
            var table = CheckName(query.Collection, "Collection name");
            var ns = CheckNamespace(query.Namespace);
            var topK = query.TopK <= 0 ? 10 : query.TopK;
            if (topK > MaxTopK)
            {
                throw VdbException.Invalid($"Query.TopK cannot exceed {MaxTopK}.");
            }
            var filter = PgvectorFilter.Build(PortableFilter.Parse(query.FilterJson));
            var vectorText = VectorText(vector);

            return Run(ctx, conn =>
            {
                var info = GetInfo(ctx, conn, table);
                if (vector.Length != info.Dimension)
                {
                    throw VdbException.Invalid($"Collection '{table}' has {info.Dimension} dimensions; the query vector has {vector.Length}.");
                }
                var op = Operator(info.Metric);
                var where = Where(ns, filter);
                var columns = "id, text, metadata::text" + (query.IncludeVectors ? ", embedding::text" : ", NULL");
                using var tx = conn.BeginTransaction();
                // HNSW returns at most ef_search rows (default 40), and iterative scans keep filtered searches from coming back short.
                Exec(ctx, conn, $"SELECT set_config('hnsw.ef_search', '{Math.Max(40, topK)}', true), set_config('hnsw.iterative_scan', 'relaxed_order', true)");
                using var cmd = Command(ctx, conn,
                    $"SELECT {columns}, embedding {op} @q::vector AS d FROM {Qualified(ctx, table)}{where} ORDER BY embedding {op} @q::vector LIMIT @k");
                cmd.Parameters.AddWithValue("q", vectorText);
                cmd.Parameters.AddWithValue("k", topK);
                AddWhereParameters(cmd, ns, filter);

                var matches = new List<(VdbMatch Match, double Distance)>();
                using (var reader = cmd.ExecuteReaderAsync(ctx.Token).GetAwaiter().GetResult())
                {
                    while (reader.Read())
                    {
                        var distance = reader.GetDouble(4);
                        var (score, similarity) = Scores(info.Metric, distance);
                        if (query.MinScore > 0 && (decimal)similarity < query.MinScore)
                        {
                            continue;
                        }
                        matches.Add((new VdbMatch
                        {
                            Id = reader.GetString(0),
                            Score = (decimal)score,
                            Similarity = (decimal)similarity,
                            Text = reader.GetString(1),
                            MetadataJson = reader.GetString(2),
                            Vector = query.IncludeVectors ? ParseVector(reader.GetString(3)) : new List<decimal>(),
                        }, distance));
                    }
                }
                tx.Commit();
                // relaxed_order can return rows slightly out of order: sort by distance again.
                return matches.OrderBy(m => m.Distance).Select(m => m.Match).ToList();
            });
        }

        public List<VdbRecord> Fetch(CallContext ctx, string collection, IReadOnlyList<string> ids, string ns, bool includeVectors)
        {
            var table = CheckName(collection, "Collection name");
            ns = CheckNamespace(ns);
            return Run(ctx, conn =>
            {
                GetInfo(ctx, conn, table);
                var found = new Dictionary<string, VdbRecord>(StringComparer.Ordinal);
                foreach (var batch in ids.Chunk(FetchBatchSize))
                {
                    var columns = "id, text, metadata::text" + (includeVectors ? ", embedding::text" : ", NULL");
                    using var cmd = Command(ctx, conn,
                        $"SELECT {columns} FROM {Qualified(ctx, table)} WHERE id = ANY(@ids)" + (ns.Length > 0 ? " AND namespace = @ns" : ""));
                    cmd.Parameters.AddWithValue("ids", batch.ToArray());
                    if (ns.Length > 0)
                    {
                        cmd.Parameters.AddWithValue("ns", ns);
                    }
                    using var reader = cmd.ExecuteReaderAsync(ctx.Token).GetAwaiter().GetResult();
                    while (reader.Read())
                    {
                        found[reader.GetString(0)] = new VdbRecord
                        {
                            Id = reader.GetString(0),
                            Text = reader.GetString(1),
                            MetadataJson = reader.GetString(2),
                            Vector = includeVectors ? ParseVector(reader.GetString(3)) : new List<decimal>(),
                            VectorBase64 = "",
                        };
                    }
                }
                // Keep the order of the requested ids.
                return ids.Where(found.ContainsKey).Select(id => found[id]).ToList();
            });
        }

        public void Delete(CallContext ctx, string collection, IReadOnlyList<string> ids, string ns)
        {
            var table = CheckName(collection, "Collection name");
            ns = CheckNamespace(ns);
            Run(ctx, conn =>
            {
                GetInfo(ctx, conn, table);
                foreach (var batch in ids.Chunk(DeleteBatchSize))
                {
                    using var cmd = Command(ctx, conn,
                        $"DELETE FROM {Qualified(ctx, table)} WHERE id = ANY(@ids)" + (ns.Length > 0 ? " AND namespace = @ns" : ""));
                    cmd.Parameters.AddWithValue("ids", batch.ToArray());
                    if (ns.Length > 0)
                    {
                        cmd.Parameters.AddWithValue("ns", ns);
                    }
                    cmd.ExecuteNonQueryAsync(ctx.Token).GetAwaiter().GetResult();
                }
                return true;
            });
        }

        public void DeleteByFilter(CallContext ctx, string collection, string filterJson, string ns)
        {
            var table = CheckName(collection, "Collection name");
            ns = CheckNamespace(ns);
            var portable = PortableFilter.Parse(filterJson)
                ?? throw VdbException.Invalid("FilterJson cannot be empty for DeleteByFilter. Use DeleteCollection to remove everything.");
            var filter = PgvectorFilter.Translate(portable);
            Run(ctx, conn =>
            {
                GetInfo(ctx, conn, table);
                using var cmd = Command(ctx, conn, $"DELETE FROM {Qualified(ctx, table)}{Where(ns, filter)}");
                AddWhereParameters(cmd, ns, filter);
                cmd.ExecuteNonQueryAsync(ctx.Token).GetAwaiter().GetResult();
                return true;
            });
        }

        public long Count(CallContext ctx, string collection, string ns, string filterJson)
        {
            var table = CheckName(collection, "Collection name");
            ns = CheckNamespace(ns);
            var filter = PgvectorFilter.Build(PortableFilter.Parse(filterJson));
            return Run(ctx, conn =>
            {
                GetInfo(ctx, conn, table);
                using var cmd = Command(ctx, conn, $"SELECT count(*) FROM {Qualified(ctx, table)}{Where(ns, filter)}");
                AddWhereParameters(cmd, ns, filter);
                return Convert.ToInt64(cmd.ExecuteScalarAsync(ctx.Token).GetAwaiter().GetResult(), CultureInfo.InvariantCulture);
            });
        }

        // ---------- connection ----------

        /// <summary>Builds the Npgsql connection string from the connection settings.</summary>
        internal static string ConnectionString(CallContext ctx)
        {
            var uri = ctx.Endpoint;
            if (!CallContext.IsPostgres(uri))
            {
                throw VdbException.Invalid("For pgvector, Connection.Endpoint must look like postgresql://user@host:5432/database.");
            }
            var userInfo = Uri.UnescapeDataString(uri.UserInfo);
            if (userInfo.Contains(':'))
            {
                throw VdbException.Invalid("Don't put the password in Connection.Endpoint. Put it in Connection.ApiKey (a secret Setting).");
            }
            if (userInfo.Length == 0)
            {
                throw VdbException.Invalid("Connection.Endpoint must include the database user, e.g. postgresql://postgres@host:5432/postgres.");
            }
            var database = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));

            var sslText = OptionText(ctx, "sslMode") ?? QueryValue(uri, "sslmode") ?? "require";
            var sslMode = sslText.Replace("-", "").Replace("_", "").ToLowerInvariant() switch
            {
                "disable" => SslMode.Disable,
                "allow" => SslMode.Allow,
                "prefer" => SslMode.Prefer,
                "require" => SslMode.Require,
                "verifyca" => SslMode.VerifyCA,
                "verifyfull" => SslMode.VerifyFull,
                _ => throw VdbException.Invalid($"sslMode '{sslText}' is not supported. Use require, verify-ca or verify-full."),
            };
            var unencryptedAllowed = sslMode is SslMode.Disable or SslMode.Allow or SslMode.Prefer;
            if (unencryptedAllowed && !uri.IsLoopback && !CallContext.GetBool(ctx.Options, "allowInsecure"))
            {
                throw VdbException.Invalid("Connections must be encrypted: use sslMode require or verify-full. For local testing only, set OptionsJson to {\"allowInsecure\":true}.");
            }

            // Timeouts here are fixed so the string (and its pool) stays the same across calls;
            // each call's own budget is enforced with its cancellation token and per-command timeouts.
            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = uri.IdnHost,
                Port = uri.Port > 0 ? uri.Port : 5432,
                Database = database.Length == 0 ? "postgres" : database,
                Username = userInfo,
                Password = ctx.ApiKey,
                SslMode = sslMode,
                Timeout = 15,
                CommandTimeout = CallContext.MaxTimeoutSeconds,
                Pooling = true,
                MaxPoolSize = 10,
                ConnectionIdleLifetime = 60,
                ApplicationName = "UniversalVectorDBConnector",
            };
            return builder.ConnectionString;
        }

        // One data source (connection pool) per connection string.
        private static readonly ConcurrentDictionary<string, NpgsqlDataSource> DataSources = new();

        private static NpgsqlDataSource DataSource(CallContext ctx)
        {
            return DataSources.GetOrAdd(ConnectionString(ctx), cs =>
            {
                var builder = new NpgsqlDataSourceBuilder(cs);
                // Skip reading pg_type/pg_proc on connect: faster, and works for restricted users and poolers.
                // Vectors and JSON are sent as text and cast in SQL, so no extra type information is needed.
                builder.ConfigureTypeLoading(t => t.EnableTypeLoading(false));
                return builder.Build();
            });
        }

        private static T Run<T>(CallContext ctx, Func<NpgsqlConnection, T> work)
        {
            try
            {
                using var conn = DataSource(ctx).OpenConnectionAsync(ctx.Token).AsTask().GetAwaiter().GetResult();
                return work(conn);
            }
            catch (VdbException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw MapError(ex);
            }
        }

        internal static VdbException MapError(Exception ex)
        {
            switch (ex)
            {
                case PostgresException pe:
                    var message = "pgvector: " + pe.MessageText + (string.IsNullOrEmpty(pe.Hint) ? "" : " Hint: " + pe.Hint);
                    if (message.Length > 500)
                    {
                        message = message[..500];
                    }
                    var code = pe.SqlState switch
                    {
                        "42P01" or "3F000" or "3D000" => ErrorCodes.NotFound,
                        "42P07" => ErrorCodes.AlreadyExists,
                        "28P01" or "28000" or "42501" => ErrorCodes.Unauthorized,
                        "57014" => ErrorCodes.Timeout,
                        "53300" or "53400" => ErrorCodes.RateLimited,
                        "42704" => ErrorCodes.Unsupported,
                        "54000" => ErrorCodes.PayloadTooLarge,
                        var s when s.StartsWith("22") || s.StartsWith("23") => ErrorCodes.InvalidInput,
                        _ => ErrorCodes.ProviderError,
                    };
                    if (pe.SqlState == "42704" && pe.MessageText.Contains("vector", StringComparison.OrdinalIgnoreCase))
                    {
                        message = "pgvector: the vector extension is not enabled in this database. Run CREATE EXTENSION vector, or ask your database admin.";
                    }
                    else if (pe.MessageText.Contains("tenant/user", StringComparison.OrdinalIgnoreCase))
                    {
                        // Supabase's pooler (Supavisor) doesn't know this user on this host, usually a host from another region or cluster.
                        code = ErrorCodes.InvalidInput;
                        message = "pgvector: the connection pooler doesn't recognise this user. Copy the exact pooler host and user from your " +
                            "provider's connection settings (e.g. Supabase: Connect > Session pooler). (" + pe.MessageText + ")";
                    }
                    return new VdbException(code, message);
                case OperationCanceledException:
                case TimeoutException:
                case NpgsqlException { InnerException: TimeoutException }:
                    return new VdbException(ErrorCodes.Timeout, "The call ran out of its time budget.");
                case NpgsqlException { InnerException: SocketException or IOException } ne:
                    return new VdbException(ErrorCodes.NetworkError, "Could not reach the database: " + ne.InnerException!.Message);
                case NpgsqlException ne:
                    return new VdbException(ErrorCodes.NetworkError, "pgvector: " + ne.Message);
                default:
                    return new VdbException(ErrorCodes.ProviderError, "pgvector: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---------- helpers ----------

        /// <summary>Cosine returns cosine similarity as Score; euclidean returns the distance; dot returns the inner product.</summary>
        internal static (double Score, double Similarity) Scores(string metric, double distance) => metric switch
        {
            "cosine" => (1 - distance, Math.Clamp((2 - distance) / 2, 0, 1)), // distance = 1 - cos
            "euclidean" => (distance, 1 / (1 + Math.Max(distance, 0))),
            _ => (-distance, -distance), // <#> is the negative inner product
        };

        private static string Operator(string metric) => metric switch
        {
            "cosine" => "<=>",
            "euclidean" => "<->",
            _ => "<#>",
        };

        private TableInfo GetInfo(CallContext ctx, NpgsqlConnection conn, string table)
        {
            var key = CacheKey(ctx, table);
            if (InfoCache.TryGetValue(key, out var cached) && cached.Expires > DateTime.UtcNow)
            {
                return cached.Info;
            }
            var info = ReadInfo(ctx, conn, table);
            InfoCache[key] = (info, DateTime.UtcNow.AddMinutes(5));
            return info;
        }

        private static TableInfo ReadInfo(CallContext ctx, NpgsqlConnection conn, string table)
        {
            using var cmd = Command(ctx, conn, "SELECT to_regclass(@name) IS NOT NULL, obj_description(to_regclass(@name), 'pg_class')");
            cmd.Parameters.AddWithValue("name", Qualified(ctx, table));
            using var reader = cmd.ExecuteReaderAsync(ctx.Token).GetAwaiter().GetResult();
            reader.Read();
            if (!reader.GetBoolean(0))
            {
                InfoCache.TryRemove(CacheKey(ctx, table), out _);
                throw new VdbException(ErrorCodes.NotFound, $"pgvector: collection '{table}' was not found in schema '{Schema(ctx)}'.");
            }
            JsonObject? meta = null;
            if (!reader.IsDBNull(1))
            {
                try
                {
                    meta = JsonNode.Parse(reader.GetString(1)) as JsonObject;
                }
                catch (JsonException)
                {
                    meta = null;
                }
            }
            if (meta?[Marker] == null || meta["metric"] == null || meta["dimension"] == null)
            {
                throw VdbException.Invalid($"A table named '{table}' exists but was not created by this connector, so it is left alone. Pick another collection name.");
            }
            return new TableInfo(meta["metric"]!.ToString(), meta["dimension"]!.GetValue<int>());
        }

        private static void EnsureExtension(CallContext ctx, NpgsqlConnection conn)
        {
            using (var check = Command(ctx, conn, "SELECT 1 FROM pg_extension WHERE extname = 'vector'"))
            {
                if (check.ExecuteScalarAsync(ctx.Token).GetAwaiter().GetResult() != null)
                {
                    return;
                }
            }
            try
            {
                Exec(ctx, conn, "CREATE EXTENSION IF NOT EXISTS vector");
            }
            catch (PostgresException ex)
            {
                throw new VdbException(ErrorCodes.Unsupported,
                    "pgvector: the vector extension is not enabled in this database, and this user cannot enable it (" + ex.MessageText + "). " +
                    "Enable it once with CREATE EXTENSION vector, or in your provider's dashboard (e.g. Supabase: Database > Extensions).");
            }
        }

        private static string Where(string ns, string? filter)
        {
            var parts = new List<string>();
            if (ns.Length > 0)
            {
                parts.Add("namespace = @ns");
            }
            if (filter != null)
            {
                parts.Add("metadata @@ @filter::jsonpath");
            }
            return parts.Count == 0 ? "" : " WHERE " + string.Join(" AND ", parts);
        }

        private static void AddWhereParameters(NpgsqlCommand cmd, string ns, string? filter)
        {
            if (ns.Length > 0)
            {
                cmd.Parameters.AddWithValue("ns", ns);
            }
            if (filter != null)
            {
                cmd.Parameters.AddWithValue("filter", filter);
            }
        }

        private static NpgsqlCommand Command(CallContext ctx, NpgsqlConnection conn, string sql)
        {
            return new NpgsqlCommand(sql, conn)
            {
                CommandTimeout = (int)Math.Max(1, Math.Floor(ctx.Remaining.TotalSeconds)),
            };
        }

        private static void Exec(CallContext ctx, NpgsqlConnection conn, string sql)
        {
            using var cmd = Command(ctx, conn, sql);
            cmd.ExecuteNonQueryAsync(ctx.Token).GetAwaiter().GetResult();
        }

        internal static string VectorText(float[] vector)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < vector.Length; i++)
            {
                if (!float.IsFinite(vector[i]))
                {
                    throw VdbException.Invalid("Vectors cannot contain NaN or infinite values.");
                }
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append(vector[i].ToString(CultureInfo.InvariantCulture));
            }
            return sb.Append(']').ToString();
        }

        internal static List<decimal> ParseVector(string text)
        {
            var inner = text.Trim().TrimStart('[').TrimEnd(']');
            if (inner.Length == 0)
            {
                return new List<decimal>();
            }
            return VectorCodec.ToDecimals(inner.Split(',').Select(s => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture)));
        }

        private static void ValidateIndexes(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }
            JsonObject? obj;
            try
            {
                obj = JsonNode.Parse(json) as JsonObject;
            }
            catch (JsonException)
            {
                obj = null;
            }
            if (obj == null)
            {
                throw VdbException.Invalid("Spec.MetadataIndexesJson must be a JSON object like {\"category\":\"keyword\"}.");
            }
            foreach (var (field, _) in obj)
            {
                if (field.StartsWith('_'))
                {
                    throw VdbException.Invalid($"Metadata field '{field}' is reserved (fields starting with _ are used by the connector).");
                }
            }
        }

        private static string CheckName(string? name, string what)
        {
            name = (name ?? "").Trim();
            if (!NameRegex().IsMatch(name))
            {
                throw VdbException.Invalid($"{what} must be 1-63 characters: letters, digits, _ or -.");
            }
            return name;
        }

        private static string Schema(CallContext ctx)
        {
            return string.IsNullOrWhiteSpace(ctx.Database) ? "public" : CheckName(ctx.Database, "Connection.Database (the schema)");
        }

        private static string CheckNamespace(string? ns)
        {
            ns ??= "";
            if (ns.Contains('\0') || ns.Length > 512)
            {
                throw VdbException.Invalid("Namespace must be at most 512 characters, without NUL characters.");
            }
            return ns;
        }

        private static void CheckId(string id)
        {
            if (id.Contains('\0') || Encoding.UTF8.GetByteCount(id) > MaxIdBytes)
            {
                throw VdbException.Invalid($"Record ids for pgvector must be at most {MaxIdBytes} bytes, without NUL characters.");
            }
        }

        /// <summary>"schema"."table". Names are validated first, so quoting can't be broken.</summary>
        private static string Qualified(CallContext ctx, string table) => $"\"{Schema(ctx)}\".\"{table}\"";

        private static string QuoteLiteral(string text) => "'" + text.Replace("'", "''") + "'";

        private static string CacheKey(CallContext ctx, string table) => ctx.Endpoint + "|" + Schema(ctx) + "|" + table;

        private static string? OptionText(CallContext ctx, string key)
        {
            return ctx.Options[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        }

        private static string? QueryValue(Uri uri, string key)
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 && parts[0].Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    return Uri.UnescapeDataString(parts[1]);
                }
            }
            return null;
        }

        [GeneratedRegex("^[A-Za-z0-9_-]{1,63}$")]
        private static partial Regex NameRegex();
    }
}
