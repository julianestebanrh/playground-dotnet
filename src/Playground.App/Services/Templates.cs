namespace Playground.App.Services;

/// <param name="Aligned">When true the package version follows the SDK major (EF Core 10 for net10.0).</param>
public sealed record PackageSpec(string Id, bool Aligned);

public sealed record Template(
    string Id, string Name, string Description, string Icon, string[] Tags,
    IReadOnlyDictionary<string, string> Files, PackageSpec[] Packages, string? Db = null, int MinSdk = 0);

public static class Templates
{
    public static IReadOnlyList<Template> All { get; } = Build();

    public static Template Get(string id) =>
        All.FirstOrDefault(t => t.Id == id) ?? throw new Core.ApiException(404, $"Unknown template '{id}'.");

    static List<Template> Build() =>
    [
        new("hello", "Hello C#", "Console basics, LINQ and the Pg helpers in one minute.", "sparkles", ["console", "start here"],
            new Dictionary<string, string> { ["Program.cs"] = Hello }, []),

        new("linq", "LINQ Lab", "foreach vs LINQ vs PLINQ vs Span on 200k records, with live comparison bars.", "zap", ["linq", "perf"],
            new Dictionary<string, string> { ["Program.cs"] = LinqLab }, []),

        new("bench", "Micro-benchmarks", "Strings, parsing and allocations measured with Pg.Bench.", "gauge", ["perf", "alloc"],
            new Dictionary<string, string> { ["Program.cs"] = Bench }, []),

        new("async", "Async & Parallel", "Sequential vs WhenAll vs Parallel.ForEachAsync, channels, CPU-bound work.", "workflow", ["async", "perf"],
            new Dictionary<string, string> { ["Program.cs"] = AsyncDemo }, []),

        new("efsqlite", "EF Core + SQLite", "A shop model, seeding, N+1 detection and tracked vs no-tracking. Zero setup.", "database", ["ef core", "sqlite", "queries"],
            new Dictionary<string, string> { ["Program.cs"] = EfSqliteProgram, ["Models.cs"] = EfModels, ["ShopContext.cs"] = EfContext("options.UseSqlite(Pg.SqliteConnectionString)") },
            [new("Microsoft.EntityFrameworkCore.Sqlite", true)], "sqlite"),

        new("dapper", "Dapper + SQLite", "Raw SQL with Dapper; every command shows up in the Queries tab.", "table", ["dapper", "sqlite", "queries"],
            new Dictionary<string, string> { ["Program.cs"] = DapperDemo },
            [new("Dapper", false), new("Microsoft.Data.Sqlite", true)], "sqlite"),

        new("postgres", "PostgreSQL (Docker)", "EF Core + Npgsql against a container you create in the Databases panel.", "elephant", ["ef core", "postgres", "docker"],
            new Dictionary<string, string> { ["Program.cs"] = EfServerProgram("PostgreSQL"), ["Models.cs"] = EfModels, ["ShopContext.cs"] = EfContext("options.UseNpgsql(Pg.Connection())") },
            [new("Npgsql.EntityFrameworkCore.PostgreSQL", true)], "postgres"),

        // Pomelo stops at EF Core 9. Microting's fork of it has a version for 9, 10 and 11, over the same MySqlConnector the console uses.
        new("mysql", "MySQL (Docker)", "EF Core + MySQL against a container you create in the Databases panel.", "database", ["ef core", "mysql", "docker"],
            new Dictionary<string, string> { ["Program.cs"] = EfServerProgram("MySQL"), ["Models.cs"] = EfModels, ["ShopContext.cs"] = EfContext("options.UseMySql(Pg.Connection(), ServerVersion.AutoDetect(Pg.Connection()))") },
            [new("Microting.EntityFrameworkCore.MySql", true)], "mysql", MinSdk: 9),

        new("sqlserver", "SQL Server (Docker)", "EF Core + SQL Server against a container you create in the Databases panel.", "server", ["ef core", "sql server", "docker"],
            new Dictionary<string, string> { ["Program.cs"] = EfServerProgram("SQL Server"), ["Models.cs"] = EfModels, ["ShopContext.cs"] = EfContext("options.UseSqlServer(Pg.Connection())") },
            [new("Microsoft.EntityFrameworkCore.SqlServer", true)], "sqlserver"),

        new("single", "Single file", "One Program.cs with #:package directives, the way dotnet run Program.cs takes it. .NET 10 or later.", "file", ["console", ".net 10"],
            new Dictionary<string, string> { ["Program.cs"] = SingleFile }, []),

        new("blank", "Blank", "An empty Program.cs.", "file", ["console"],
            new Dictionary<string, string> { ["Program.cs"] = "Console.WriteLine(\"Hello!\");\n" }, []),
    ];

    // ───────────────────────────────────────────────────────────────────────────────

    const string SingleFile = """
        // A .NET file-based app: this one file is the whole project. From a terminal: dotnet run Program.cs
        // NuGet packages go at the top, as in #:package Humanizer@2.14.1 (the Packages panel writes them for you).
        var numbers = Enumerable.Range(1, 10).ToArray();
        numbers.Where(n => n % 2 == 0).Dump("Even numbers");

        """;

    const string Hello = """
        // Welcome to Playground .NET ✨   Press ▶ Run  (Ctrl/⌘ + Enter)
        // Console output appears in Output. The Pg.* helpers feed the Metrics, Tables and Queries tabs.

        using System.Runtime.InteropServices;

        Console.WriteLine($"Hello from .NET {Environment.Version} on {RuntimeInformation.OSDescription}");

        var people = new[]
        {
            new Person("Ada", 36, "London"),
            new Person("Linus", 54, "Portland"),
            new Person("Grace", 85, "Arlington"),
            new Person("Margaret", 88, "Boston"),
        };

        // .Dump() renders any object or sequence in the Tables tab
        people.Where(p => p.Age > 40).OrderByDescending(p => p.Age).Dump("People over 40");

        // One-shot timing (includes JIT time) ...
        var total = Pg.Time("Sum of 1..10M", () => Enumerable.Range(1, 10_000_000).Sum(x => (long)x));
        Console.WriteLine($"total = {total:N0}");

        // ... and a steady-state benchmark with allocations per operation
        Pg.Bench("string.Join of 1000 numbers", () => string.Join(",", Enumerable.Range(0, 1000)));

        record Person(string Name, int Age, string City);
        """;

    const string LinqLab = """
        // LINQ Lab — how much does each style cost? Run it, then open Metrics.
        // Tip: switch the toolbar to Release (default). Debug builds make every number meaningless.

        var rng = new Random(42);
        var orders = Enumerable.Range(1, 200_000)
            .Select(i => new Order(i, rng.Next(1, 5_000), Math.Round(rng.NextDouble() * 500, 2),
                                   (Status)rng.Next(0, 4), DateTime.UnixEpoch.AddDays(rng.Next(0, 4_000))))
            .ToArray();

        Console.WriteLine($"{orders.Length:N0} orders generated");

        // ── 1. Revenue of shipped orders ───────────────────────────────────────────
        Pg.Section("Revenue of shipped orders");

        Pg.Bench("foreach", () =>
        {
            var sum = 0.0;
            foreach (var o in orders) if (o.Status == Status.Shipped) sum += o.Total;
            return sum;
        });
        Pg.Bench("LINQ  Where + Sum", () => orders.Where(o => o.Status == Status.Shipped).Sum(o => o.Total));
        Pg.Bench("PLINQ AsParallel", () => orders.AsParallel().Where(o => o.Status == Status.Shipped).Sum(o => o.Total));
        Pg.Bench("Span loop", () =>
        {
            var sum = 0.0;
            foreach (ref readonly var o in orders.AsSpan()) if (o.Status == Status.Shipped) sum += o.Total;
            return sum;
        });

        // ── 2. Top customers ───────────────────────────────────────────────────────
        Pg.Section("Top 5 customers by revenue");

        Pg.Bench("GroupBy + OrderBy", () => orders.GroupBy(o => o.CustomerId)
            .Select(g => (Customer: g.Key, Revenue: g.Sum(o => o.Total)))
            .OrderByDescending(x => x.Revenue).Take(5).ToList());

        Pg.Bench("Dictionary accumulate", () =>
        {
            var totals = new Dictionary<int, double>();
            foreach (var o in orders) totals[o.CustomerId] = totals.GetValueOrDefault(o.CustomerId) + o.Total;
            return totals.OrderByDescending(kv => kv.Value).Take(5).ToList();
        });

        orders.GroupBy(o => o.CustomerId)
              .Select(g => new { Customer = g.Key, Orders = g.Count(), Revenue = Math.Round(g.Sum(o => o.Total), 2) })
              .OrderByDescending(x => x.Revenue).Take(5)
              .Dump("Top 5 customers");

        // ── 3. Deferred execution: the classic trap ────────────────────────────────
        Pg.Section("Enumerating a deferred query twice");
        var query = orders.Where(o => o.Total > 450);
        Pg.Bench("Count() then ToList() (2 passes)", () => { var n = query.Count(); return (n, query.ToList()); });
        Pg.Bench("ToList() once, reuse", () => { var list = query.ToList(); return (list.Count, list); });

        record Order(int Id, int CustomerId, double Total, Status Status, DateTime Date);
        enum Status { Pending, Paid, Shipped, Cancelled }
        """;

    const string Bench = """
        // Micro-benchmarks: Pg.Bench warms up, calibrates, samples and reports mean / p95 / ops per second / allocations.
        // Compare entries inside one Pg.Section — the Metrics tab draws bars relative to the fastest.

        using System.Text;

        var parts = Enumerable.Range(0, 1_000).Select(i => i.ToString()).ToArray();

        Pg.Section("Building one string from 1,000 parts");
        Pg.Bench("s += part",       () => { var s = ""; foreach (var p in parts) s += p; return s; });
        Pg.Bench("StringBuilder",   () => { var sb = new StringBuilder(); foreach (var p in parts) sb.Append(p); return sb.ToString(); });
        Pg.Bench("string.Concat",   () => string.Concat(parts));
        Pg.Bench("string.Join",     () => string.Join("", parts));

        Pg.Section("Parsing an integer");
        const string text = "1234567";
        Pg.Bench("int.Parse(string)",      () => int.Parse(text));
        Pg.Bench("int.Parse(ReadOnlySpan)", () => int.Parse(text.AsSpan()));
        Pg.Bench("Convert.ToInt32",        () => Convert.ToInt32(text));

        Pg.Section("Allocation: struct vs class");
        Pg.Bench("class Point (heap)",  () => { var p = new PointC(1, 2); return p.X + p.Y; });
        Pg.Bench("struct Point (stack)", () => { var p = new PointS(1, 2); return p.X + p.Y; });

        class PointC(int x, int y) { public int X { get; } = x; public int Y { get; } = y; }
        readonly struct PointS(int x, int y) { public int X { get; } = x; public int Y { get; } = y; }
        """;

    const string AsyncDemo = """
        // Async & parallelism. Every step is timed with Pg.TimeAsync — see Metrics.

        using System.Threading.Channels;

        const int Requests = 20;
        async Task<int> FakeRequest(int i) { await Task.Delay(100); return i; }

        Pg.Section("20 requests of ~100 ms each");

        await Pg.TimeAsync("sequential await", async () =>
        {
            for (var i = 0; i < Requests; i++) await FakeRequest(i);
            return 0;
        });

        await Pg.TimeAsync("Task.WhenAll", async () => (await Task.WhenAll(Enumerable.Range(0, Requests).Select(FakeRequest))).Length);

        await Pg.TimeAsync("Parallel.ForEachAsync (4)", async () =>
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, Requests), new ParallelOptions { MaxDegreeOfParallelism = 4 },
                async (i, _) => await FakeRequest(i));
            return 0;
        });

        Pg.Section("CPU-bound: 40 chunks of work");
        static double Work(int seed) { var x = 0.0; for (var i = 1; i < 2_000_000; i++) x += Math.Sqrt(i * (seed + 1)); return x; }

        Pg.Time("for loop", () => { var t = 0.0; for (var i = 0; i < 40; i++) t += Work(i); return t; });
        Pg.Time("Parallel.For", () => { var t = 0.0; var gate = new object(); Parallel.For(0, 40, i => { var w = Work(i); lock (gate) t += w; }); return t; });

        Pg.Section("Producer / consumer with Channel<T>");
        await Pg.TimeAsync("1 producer, 4 consumers", async () =>
        {
            var channel = Channel.CreateBounded<int>(64);
            var consumed = 0;
            var consumers = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
            {
                await foreach (var item in channel.Reader.ReadAllAsync()) { await Task.Delay(1); Interlocked.Increment(ref consumed); }
            })).ToArray();
            for (var i = 0; i < 400; i++) await channel.Writer.WriteAsync(i);
            channel.Writer.Complete();
            await Task.WhenAll(consumers);
            return consumed;
        });
        """;

    const string DapperDemo = """"
        // Dapper + SQLite. .Profile() wraps the connection so every command is timed in the Queries tab.

        using Dapper;
        using Microsoft.Data.Sqlite;

        if (File.Exists(Pg.SqlitePath)) File.Delete(Pg.SqlitePath);
        using var db = new SqliteConnection(Pg.SqliteConnectionString).Profile();
        db.Open();

        db.Execute("""
            create table customers (id integer primary key, name text not null, country text not null);
            create table orders (id integer primary key, customer_id integer not null, total real not null, created text not null);
            create index ix_orders_customer on orders(customer_id);
            """);

        var rng = new Random(1);
        string[] countries = ["US", "DE", "FR", "JP", "BR", "ES"];

        Pg.Time("Insert 20k orders in one transaction", () =>
        {
            using var tx = db.BeginTransaction();
            db.Execute("insert into customers(id, name, country) values (@Id, @Name, @Country)",
                Enumerable.Range(1, 500).Select(i => new { Id = i, Name = $"Customer {i}", Country = countries[i % countries.Length] }), tx);
            db.Execute("insert into orders(customer_id, total, created) values (@C, @T, @D)",
                Enumerable.Range(1, 20_000).Select(i => new { C = rng.Next(1, 501), T = Math.Round(rng.NextDouble() * 300, 2), D = DateTime.UnixEpoch.AddDays(i % 3000).ToString("yyyy-MM-dd") }), tx);
            tx.Commit();
        });

        Pg.Section("Revenue per country");
        db.Query("""
            select c.country, count(*) as orders, round(sum(o.total), 2) as revenue
            from orders o join customers c on c.id = o.customer_id
            group by c.country order by revenue desc
            """).Dump("Revenue per country");

        Pg.Section("The index matters");
        int Orders() => db.Query<double>("select total from orders where customer_id = @id", new { id = 42 }).Count();
        Orders(); // the first call pays for the JIT and cold caches, which would hide what the index does
        Pg.Time("customer #42 (indexed)", () => Orders());
        db.Execute("drop index ix_orders_customer");
        Orders();
        Pg.Time("customer #42 (no index)", () => Orders());
        db.Execute("create index ix_orders_customer on orders(customer_id)"); // back, for the SQL tab

        Pg.Section("N+1 with raw SQL (watch the Queries tab)");
        Pg.Time("one query per customer", () =>
        {
            var sum = 0.0;
            foreach (var id in db.Query<int>("select id from customers limit 25"))
                sum += db.ExecuteScalar<double>("select coalesce(sum(total), 0) from orders where customer_id = @id", new { id });
            return sum;
        });
        """";

    const string EfSqliteProgram = """
        // EF Core + SQLite. The database is a file in the project folder (data.db), recreated on every run.
        // Open the Queries tab to see each SQL command, its duration and N+1 warnings.

        using Microsoft.EntityFrameworkCore;

        using var db = new ShopContext();
        db.Database.EnsureDeleted();
        db.Database.EnsureCreated();
        Pg.Time("Seed 8 categories + 3,000 products", () => Seed(db));

        // ── 1. A first query ───────────────────────────────────────────────────────
        Pg.Section("A first query");
        var expensive = db.Products
            .Where(p => p.Price > 400)
            .OrderByDescending(p => p.Price)
            .Take(5)
            .Select(p => new { p.Name, p.Price, Category = p.Category.Name });

        Console.WriteLine(expensive.ToQueryString());   // the SQL EF will send
        expensive.ToList().Dump("Most expensive products");

        // ── 2. The N+1 trap ────────────────────────────────────────────────────────
        Pg.Section("N+1 versus one query");
        Pg.Time("N+1: one COUNT per category", () =>
        {
            var total = 0;
            foreach (var c in db.Categories.ToList())
                total += db.Products.Count(p => p.CategoryId == c.Id);
            return total;
        });
        Pg.Time("1 query: GroupBy", () => db.Products
            .GroupBy(p => p.Category.Name)
            .Select(g => new { Category = g.Key, Products = g.Count(), AvgPrice = Math.Round(g.Average(p => p.Price), 2) })
            .OrderByDescending(x => x.Products)
            .ToList()
            .Dump("Per category"));

        // ── 3. Change tracking cost ───────────────────────────────────────────────
        Pg.Section("Tracking vs AsNoTracking (3,000 rows)");
        Pg.Bench("ToList (tracked)", () => { db.ChangeTracker.Clear(); return db.Products.ToList().Count; });
        Pg.Bench("ToList AsNoTracking", () => db.Products.AsNoTracking().ToList().Count);
        Pg.Bench("Select only needed columns", () => db.Products.Select(p => new { p.Id, p.Name }).ToList().Count);

        static void Seed(ShopContext db)
        {
            var rng = new Random(7);
            var cats = new[] { "Books", "Games", "Garden", "Kitchen", "Music", "Outdoor", "Tech", "Toys" }
                .Select(n => new Category { Name = n }).ToList();
            db.AddRange(cats);
            db.AddRange(Enumerable.Range(1, 3_000).Select(i => new Product
            {
                Name = $"Product {i:0000}",
                Price = Math.Round(rng.NextDouble() * 495 + 5, 2),
                Stock = rng.Next(0, 200),
                Category = cats[rng.Next(cats.Count)],
            }));
            db.SaveChanges();
        }
        """;

    const string EfModels = """
        public class Category
        {
            public int Id { get; set; }
            public string Name { get; set; } = "";
            public List<Product> Products { get; set; } = [];
        }

        public class Product
        {
            public int Id { get; set; }
            public string Name { get; set; } = "";
            public double Price { get; set; }
            public int Stock { get; set; }
            public int CategoryId { get; set; }
            public Category Category { get; set; } = null!;
        }
        """;

    static string EfContext(string useProvider) => $$"""
        using Microsoft.EntityFrameworkCore;

        public class ShopContext : DbContext
        {
            public DbSet<Category> Categories => Set<Category>();
            public DbSet<Product> Products => Set<Product>();

            protected override void OnConfiguring(DbContextOptionsBuilder options)
                // UsePgProfiler() sends every SQL command to the Queries tab. Remove it for production code.
                => {{useProvider}}.UsePgProfiler();

            protected override void OnModelCreating(ModelBuilder b)
                => b.Entity<Product>().HasIndex(p => p.CategoryId);
        }
        """;

    static string EfServerProgram(string product) => $$"""
        // EF Core + {{product}}.
        // 1) Open the Databases panel and create a {{product}} container (one click, needs Docker).
        // 2) Turn on "Use in this project" for it. Pg.Connection() is the first {{product}} database linked to the project.
        // 3) Run.

        using Microsoft.EntityFrameworkCore;

        using var db = new ShopContext();
        Pg.Time("Connect + recreate schema", () => { db.Database.EnsureDeleted(); db.Database.EnsureCreated(); });
        Pg.Time("Seed 8 categories + 3,000 products", () => Seed(db));

        Pg.Section("Queries");
        db.Products.Where(p => p.Price > 400).OrderByDescending(p => p.Price).Take(5)
            .Select(p => new { p.Name, p.Price, Category = p.Category.Name })
            .ToList().Dump("Most expensive products");

        db.Products.GroupBy(p => p.Category.Name)
            .Select(g => new { Category = g.Key, Products = g.Count(), AvgPrice = Math.Round(g.Average(p => p.Price), 2) })
            .ToList().Dump("Per category");

        Pg.Section("Tracking vs AsNoTracking");
        Pg.Bench("ToList (tracked)", () => { db.ChangeTracker.Clear(); return db.Products.ToList().Count; }, 1500);
        Pg.Bench("ToList AsNoTracking", () => db.Products.AsNoTracking().ToList().Count, 1500);

        static void Seed(ShopContext db)
        {
            var rng = new Random(7);
            var cats = new[] { "Books", "Games", "Garden", "Kitchen", "Music", "Outdoor", "Tech", "Toys" }
                .Select(n => new Category { Name = n }).ToList();
            db.AddRange(cats);
            db.AddRange(Enumerable.Range(1, 3_000).Select(i => new Product
            {
                Name = $"Product {i:0000}",
                Price = Math.Round(rng.NextDouble() * 495 + 5, 2),
                Stock = rng.Next(0, 200),
                Category = cats[rng.Next(cats.Count)],
            }));
            db.SaveChanges();
        }
        """;
}
