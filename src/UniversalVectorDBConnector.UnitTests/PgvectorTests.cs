using Npgsql;
using UniversalVectorDBConnector.Adapters.Pgvector;
using UniversalVectorDBConnector.Core;
using Xunit;

namespace UniversalVectorDBConnector.UnitTests
{
    public class PgvectorFilterTests
    {
        private static string T(string portable) => PgvectorFilter.Translate(PortableFilter.Parse(portable)!);

        [Fact]
        public void Shorthand_Operators_AndImplicitAnd()
        {
            Assert.Equal("$.\"category\" == \"invoice\"", T("{\"category\":\"invoice\"}"));
            Assert.Equal("($.\"category\" == \"invoice\" && $.\"year\" >= 2024)", T("{\"category\":\"invoice\",\"year\":{\"$gte\":2024}}"));
            Assert.Equal("!($.\"a\" == true)", T("{\"a\":{\"$ne\":true}}"));
            Assert.Equal("$.\"d\" < \"2024-06-01\"", T("{\"d\":{\"$lt\":\"2024-06-01\"}}"));
            Assert.Equal("$.\"x\" > -1.5", T("{\"x\":{\"$gt\":-1.5}}"));
        }

        [Fact]
        public void InNinExists()
        {
            Assert.Equal("($.\"t\" == \"a\" || $.\"t\" == 2)", T("{\"t\":{\"$in\":[\"a\",2]}}"));
            Assert.Equal("!($.\"t\" == \"a\")", T("{\"t\":{\"$nin\":[\"a\"]}}"));
            Assert.Equal("exists($.\"x\")", T("{\"x\":{\"$exists\":true}}"));
            Assert.Equal("!(exists($.\"x\"))", T("{\"x\":{\"$exists\":false}}"));
        }

        [Fact]
        public void Logical()
        {
            Assert.Equal("($.\"a\" == 1 || $.\"b\" == 2)", T("{\"$or\":[{\"a\":1},{\"b\":2}]}"));
            Assert.Equal("!(($.\"a\" == 1 && $.\"b\" == 2))", T("{\"$not\":{\"a\":1,\"b\":2}}"));
        }

        [Fact]
        public void FieldNamesAndValues_AreEscaped()
        {
            // Quotes and backslashes can't break out of the jsonpath string literals.
            Assert.Equal("$.\"we\\u0022ird\\\\key\" == \"x\\u0022 || true\"", T("{\"we\\\"ird\\\\key\":\"x\\\" || true\"}"));
        }

        [Fact]
        public void BadInput()
        {
            Assert.Equal(ErrorCodes.Unsupported, Assert.Throws<VdbException>(() => T("{\"a\":{\"$regex\":\"x\"}}")).Code);
            Assert.Equal(ErrorCodes.InvalidInput, Assert.Throws<VdbException>(() => T("{\"a\":[1]}")).Code);
            Assert.Equal(ErrorCodes.InvalidInput, Assert.Throws<VdbException>(() => T("{\"a\":{\"$gt\":true}}")).Code);
            Assert.Equal(ErrorCodes.InvalidInput, Assert.Throws<VdbException>(() => T("{\"a\":{\"$gt\":1e300}}")).Code);
        }
    }

    public class PgvectorConnectionTests
    {
        private static string Cs(string endpoint, string options = "")
        {
            using var ctx = CallContext.Create(new VdbConnection { Provider = "pgvector", Endpoint = endpoint, ApiKey = "secret", OptionsJson = options });
            return PgvectorAdapter.ConnectionString(ctx);
        }

        [Fact]
        public void Builds_FromPostgresUrl()
        {
            var b = new NpgsqlConnectionStringBuilder(Cs("postgresql://app_user@db.example.com:6543/vectors"));
            Assert.Equal("db.example.com", b.Host);
            Assert.Equal(6543, b.Port);
            Assert.Equal("vectors", b.Database);
            Assert.Equal("app_user", b.Username);
            Assert.Equal("secret", b.Password);
            Assert.Equal(SslMode.Require, b.SslMode);

            b = new NpgsqlConnectionStringBuilder(Cs("postgres://postgres@db.example.com"));
            Assert.Equal(5432, b.Port);
            Assert.Equal("postgres", b.Database);
        }

        [Fact]
        public void SslMode_FromOptionsOrQuery()
        {
            Assert.Equal(SslMode.VerifyFull, new NpgsqlConnectionStringBuilder(Cs("postgresql://u@db.example.com/d", "{\"sslMode\":\"verify-full\"}")).SslMode);
            Assert.Equal(SslMode.VerifyCA, new NpgsqlConnectionStringBuilder(Cs("postgresql://u@db.example.com/d?sslmode=verify-ca")).SslMode);
        }

        [Fact]
        public void Unencrypted_OnlyLocalOrExplicit()
        {
            var ex = Assert.Throws<VdbException>(() => Cs("postgresql://u@db.example.com/d", "{\"sslMode\":\"disable\"}"));
            Assert.Contains("encrypted", ex.Message);
            Assert.Equal(SslMode.Disable, new NpgsqlConnectionStringBuilder(Cs("postgresql://u@localhost:5433/d", "{\"sslMode\":\"disable\"}")).SslMode);
            Assert.Equal(SslMode.Disable, new NpgsqlConnectionStringBuilder(Cs("postgresql://u@db.example.com/d", "{\"sslMode\":\"disable\",\"allowInsecure\":true}")).SslMode);
        }

        [Fact]
        public void BadEndpoints_AreRejected()
        {
            Assert.Contains("password", Assert.Throws<VdbException>(() => Cs("postgresql://u:pw@db.example.com/d")).Message);
            Assert.Contains("user", Assert.Throws<VdbException>(() => Cs("postgresql://db.example.com/d")).Message);
            Assert.Contains("postgresql://", Assert.Throws<VdbException>(() => Cs("https://db.example.com")).Message);
        }

        [Fact]
        public void Scores()
        {
            Assert.Equal((1.0, 1.0), PgvectorAdapter.Scores("cosine", 0));       // same direction
            Assert.Equal((0.0, 0.5), PgvectorAdapter.Scores("cosine", 1));       // orthogonal
            Assert.Equal((2.0, 1.0 / 3), PgvectorAdapter.Scores("euclidean", 2));
            Assert.Equal((5.0, 5.0), PgvectorAdapter.Scores("dot", -5));         // <#> is the negative inner product
        }

        [Fact]
        public void PoolerTenantError_IsExplained()
        {
            var e = PgvectorAdapter.MapError(new PostgresException("(ENOTFOUND) tenant/user postgres.abc not found", "FATAL", "FATAL", "XX000"));
            Assert.Equal(ErrorCodes.InvalidInput, e.Code);
            Assert.Contains("Session pooler", e.Message);
        }

        [Fact]
        public void VectorText_RoundTrips()
        {
            var text = PgvectorAdapter.VectorText(new[] { 1f, -0.5f, 0.125f });
            Assert.Equal("[1,-0.5,0.125]", text);
            Assert.Equal(new[] { 1m, -0.5m, 0.125m }, PgvectorAdapter.ParseVector(text));
        }
    }

    /// <summary>
    /// End-to-end tests against PostgreSQL + pgvector. Skipped unless PGVECTOR_URL is set, e.g. a local container:
    ///   docker run -d --name uvdb-pgvector -p 5433:5432 -e POSTGRES_PASSWORD=local-test-pass -e POSTGRES_DB=uvdb pgvector/pgvector:pg17
    ///   PGVECTOR_URL=postgresql://postgres@localhost:5433/uvdb PGVECTOR_PASSWORD=local-test-pass PGVECTOR_OPTIONS={"sslMode":"disable"} dotnet test
    /// </summary>
    public class PgvectorLiveTests
    {
        private static readonly string? Url = Environment.GetEnvironmentVariable("PGVECTOR_URL");
        private readonly VectorDBConnector _sut = new();

        private static VdbConnection Conn(string? password = null) => new()
        {
            Provider = "pgvector",
            Endpoint = Url!,
            ApiKey = password ?? Environment.GetEnvironmentVariable("PGVECTOR_PASSWORD") ?? "",
            OptionsJson = Environment.GetEnvironmentVariable("PGVECTOR_OPTIONS") ?? "",
            Database = Environment.GetEnvironmentVariable("PGVECTOR_SCHEMA") ?? "",
            TimeoutSeconds = 60,
        };

        private static string NewName() => "uvdb_test_" + Guid.NewGuid().ToString("N")[..8];

        private static void Ok(VdbStatus s) => Assert.True(s.Success, $"{s.ErrorCode}: {s.ErrorMessage}");

        [Fact]
        public void FullLifecycle()
        {
            Assert.SkipWhen(Url == null, "PGVECTOR_URL not set");
            var c = Conn();
            var name = NewName();

            _sut.TestConnection(c, out var s, out var info);
            Ok(s);
            Assert.StartsWith("postgresql", info);

            _sut.CreateCollection(c, new VdbCollectionSpec { Name = name, Dimension = 3, Metric = "cosine", MetadataIndexesJson = "{\"category\":\"keyword\"}" }, out s);
            Ok(s);
            try
            {
                _sut.TestConnection(c, out s, out info);
                Ok(s);
                Assert.Contains("pgvector 0.", info); // the extension is enabled now
                _sut.CreateCollection(c, new VdbCollectionSpec { Name = name, Dimension = 3 }, out s);
                Assert.Equal("AlreadyExists", s.ErrorCode);

                _sut.CollectionExists(c, name, out s, out var exists);
                Ok(s);
                Assert.True(exists);
                _sut.ListCollections(c, out s, out var names);
                Ok(s);
                Assert.Contains(name, names);

                var records = new[]
                {
                    new VdbRecord { Id = "doc-1", Vector = new[] { 1m, 0m, 0m }, Text = "invoice from 2024", MetadataJson = "{\"category\":\"invoice\",\"year\":2024,\"date\":\"2024-05-01\",\"tags\":[\"paid\",\"eu\"]}" },
                    new VdbRecord { Id = "doc-2", Vector = new[] { 0.9m, 0.1m, 0m }, Text = "invoice from 2021", MetadataJson = "{\"category\":\"invoice\",\"year\":2021,\"date\":\"2021-02-10\"}" },
                    new VdbRecord { Id = "café-3", VectorBase64 = _sut.EncodeVector(new[] { 0m, 1m, 0m }), Text = "contract", MetadataJson = "{\"category\":\"contract\",\"year\":2024}" },
                };
                _sut.Upsert(c, name, records, out s, out var count);
                Ok(s);
                Assert.Equal(3, count);
                _sut.Upsert(c, name, new[] { new VdbRecord { Id = "ns-doc", Vector = new[] { 1m, 0m, 0m }, MetadataJson = "{\"category\":\"invoice\",\"year\":2024}" } }, out s, out _, "tenantA");
                Ok(s);

                // Like Qdrant: an empty namespace searches the whole collection.
                _sut.Query(c, new VdbQuery { Collection = name, Vector = new[] { 1m, 0m, 0m }, TopK = 10 }, out s, out var all);
                Ok(s);
                Assert.Equal(4, all.Count());
                Assert.Equal("café-3", all.Last().Id);

                _sut.Query(c, new VdbQuery
                {
                    Collection = name,
                    Vector = new[] { 1m, 0m, 0m },
                    TopK = 5,
                    FilterJson = "{\"category\":\"invoice\",\"year\":{\"$gte\":2023}}",
                    IncludeVectors = true,
                }, out s, out var matches);
                Ok(s);
                var list = matches.ToList();
                Assert.Equal(new[] { "doc-1", "ns-doc" }, list.Select(m => m.Id).OrderBy(x => x));
                var doc1 = list.Single(m => m.Id == "doc-1");
                Assert.Equal("invoice from 2024", doc1.Text);
                Assert.Contains("\"year\": 2024", doc1.MetadataJson);
                Assert.Equal(new[] { 1m, 0m, 0m }, doc1.Vector);
                Assert.InRange(doc1.Similarity, 0.99m, 1.0m);
                Assert.InRange(doc1.Score, 0.99m, 1.0m);

                // Text ranges (ISO dates), list fields, $not, $nin, $exists.
                Assert.Equal(new[] { "doc-1" }, Ids(name, "{\"date\":{\"$gte\":\"2024-01-01\"}}"));
                Assert.Equal(new[] { "doc-1" }, Ids(name, "{\"tags\":\"eu\"}"));
                Assert.Equal(new[] { "café-3" }, Ids(name, "{\"$not\":{\"category\":\"invoice\"}}"));
                Assert.Equal(new[] { "doc-1", "doc-2" }, Ids(name, "{\"category\":{\"$nin\":[\"x\"]},\"date\":{\"$exists\":true}}"));
                Assert.Equal(new[] { "café-3", "ns-doc" }, Ids(name, "{\"date\":{\"$exists\":false}}"));

                _sut.Query(c, new VdbQuery { Collection = name, Namespace = "tenantA", Vector = new[] { 1m, 0m, 0m } }, out s, out var nsMatches);
                Ok(s);
                Assert.Equal("ns-doc", Assert.Single(nsMatches).Id);

                _sut.Fetch(c, name, new[] { "café-3", "doc-1", "missing" }, out s, out var fetched);
                Ok(s);
                Assert.Equal(new[] { "café-3", "doc-1" }, fetched.Select(r => r.Id));

                _sut.Count(c, name, out s, out var total);
                Ok(s);
                Assert.Equal(4, total);
                _sut.Count(c, name, out s, out var invoices, null, "{\"category\":{\"$in\":[\"invoice\"]}}");
                Ok(s);
                Assert.Equal(3, invoices);
                _sut.Count(c, name, out s, out var inTenant, "tenantA");
                Ok(s);
                Assert.Equal(1, inTenant);

                // Wrong dimension is a clear InvalidInput.
                _sut.Upsert(c, name, new[] { new VdbRecord { Id = "bad", Vector = new[] { 1m, 0m } } }, out s, out _);
                Assert.Equal("InvalidInput", s.ErrorCode);

                _sut.Delete(c, name, new[] { "doc-1" }, out s);
                Ok(s);
                _sut.DeleteByFilter(c, name, "{\"year\":{\"$lt\":2022}}", out s);
                Ok(s);
                _sut.DeleteByFilter(c, name, "", out s);
                Assert.Equal("InvalidInput", s.ErrorCode);
                _sut.Count(c, name, out s, out total);
                Ok(s);
                Assert.Equal(2, total); // café-3 and ns-doc remain
            }
            finally
            {
                _sut.DeleteCollection(c, name, out s);
                Ok(s);
            }

            _sut.CollectionExists(c, name, out s, out var stillThere);
            Ok(s);
            Assert.False(stillThere);
            _sut.DeleteCollection(c, name, out s);
            Assert.Equal("NotFound", s.ErrorCode);
        }

        [Fact]
        public void LargeTopK_WithFilter_IsNotCutShort()
        {
            Assert.SkipWhen(Url == null, "PGVECTOR_URL not set");
            var c = Conn();
            var name = NewName();
            _sut.CreateCollection(c, new VdbCollectionSpec { Name = name, Dimension = 4 }, out var s);
            Ok(s);
            try
            {
                var rnd = new Random(42);
                var records = Enumerable.Range(0, 1200).Select(i => new VdbRecord
                {
                    Id = "r" + i,
                    Vector = Enumerable.Range(0, 4).Select(_ => (decimal)rnd.NextDouble()).ToArray(),
                    MetadataJson = "{\"even\":" + (i % 2 == 0 ? "true" : "false") + "}",
                });
                _sut.Upsert(c, name, records, out s, out var n);
                Ok(s);
                Assert.Equal(1200, n);

                _sut.Query(c, new VdbQuery { Collection = name, Vector = new[] { 0.5m, 0.5m, 0.5m, 0.5m }, TopK = 300, FilterJson = "{\"even\":true}" }, out s, out var matches);
                Ok(s);
                var list = matches.ToList();
                Assert.Equal(300, list.Count); // default ef_search (40) alone would return far fewer
                Assert.All(list, m => Assert.Contains("\"even\": true", m.MetadataJson));
                Assert.Equal(list.OrderByDescending(m => m.Similarity).Select(m => m.Id), list.Select(m => m.Id));
            }
            finally
            {
                _sut.DeleteCollection(c, name, out s);
            }
        }

        [Fact]
        public void DotAndEuclidean_AndLargeDimensions()
        {
            Assert.SkipWhen(Url == null, "PGVECTOR_URL not set");
            var c = Conn();
            foreach (var (metric, dim) in new[] { ("dot", 2), ("euclidean", 2), ("cosine", 3072) })
            {
                var name = NewName();
                _sut.CreateCollection(c, new VdbCollectionSpec { Name = name, Dimension = dim, Metric = metric }, out var s);
                Ok(s);
                try
                {
                    decimal[] V(decimal a, decimal b) => Enumerable.Range(0, dim).Select(i => i == 0 ? a : i == 1 ? b : 0m).ToArray();
                    _sut.Upsert(c, name, new[]
                    {
                        new VdbRecord { Id = "near", Vector = V(2m, 0m) },
                        new VdbRecord { Id = "far", Vector = V(0m, 3m) },
                    }, out s, out _);
                    Ok(s);
                    _sut.Query(c, new VdbQuery { Collection = name, Vector = V(1m, 0m), TopK = 2 }, out s, out var matches);
                    Ok(s);
                    var top = matches.First();
                    Assert.Equal("near", top.Id);
                    if (metric == "dot")
                    {
                        Assert.Equal(2m, top.Score); // inner product
                    }
                    if (metric == "euclidean")
                    {
                        Assert.Equal(1m, top.Score);   // distance
                        Assert.Equal(0.5m, top.Similarity);
                    }
                }
                finally
                {
                    _sut.DeleteCollection(c, name, out s);
                    Ok(s);
                }
            }
        }

        [Fact]
        public void ForeignTables_AreLeftAlone()
        {
            Assert.SkipWhen(Url == null, "PGVECTOR_URL not set");
            var c = Conn();
            var name = NewName();
            using (var ctx = CallContext.Create(c))
            using (var conn = new NpgsqlConnection(PgvectorAdapter.ConnectionString(ctx)))
            {
                conn.Open();
                using var cmd = new NpgsqlCommand($"CREATE TABLE \"{name}\" (id int)", conn);
                cmd.ExecuteNonQuery();
            }
            try
            {
                _sut.DeleteCollection(c, name, out var s);
                Assert.Equal("InvalidInput", s.ErrorCode);
                Assert.Contains("not created by this connector", s.ErrorMessage);
                _sut.ListCollections(c, out s, out var names);
                Ok(s);
                Assert.DoesNotContain(name, names);
                _sut.CreateCollection(c, new VdbCollectionSpec { Name = name, Dimension = 2 }, out s);
                Assert.Equal("AlreadyExists", s.ErrorCode);
            }
            finally
            {
                using var ctx = CallContext.Create(c);
                using var conn = new NpgsqlConnection(PgvectorAdapter.ConnectionString(ctx));
                conn.Open();
                using var cmd = new NpgsqlCommand($"DROP TABLE \"{name}\"", conn);
                cmd.ExecuteNonQuery();
            }
        }

        [Fact]
        public void Errors_AreMapped()
        {
            Assert.SkipWhen(Url == null, "PGVECTOR_URL not set");
            _sut.ListCollections(Conn("wrong-password"), out var s, out _);
            Assert.Equal("Unauthorized", s.ErrorCode);
            Assert.DoesNotContain("wrong-password", s.ErrorMessage);

            _sut.Query(Conn(), new VdbQuery { Collection = "does_not_exist_" + Guid.NewGuid().ToString("N")[..6], Vector = new[] { 1m } }, out s, out _);
            Assert.Equal("NotFound", s.ErrorCode);

            _sut.CreateCollection(Conn(), new VdbCollectionSpec { Name = "bad name!", Dimension = 2 }, out s);
            Assert.Equal("InvalidInput", s.ErrorCode);
        }

        private string[] Ids(string name, string filter)
        {
            _sut.Query(Conn(), new VdbQuery { Collection = name, Vector = new[] { 1m, 0m, 0m }, TopK = 10, FilterJson = filter }, out var s, out var m);
            Ok(s);
            return m.Select(x => x.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }
    }
}
