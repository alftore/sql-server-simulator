using static Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace SqlServerSimulator;

/// <summary>
/// Sessions racing on a key none of them finds, and on a sequence: the check
/// <c>IF NOT EXISTS (SELECT … WITH (UPDLOCK, HOLDLOCK))</c> before an insert
/// lets one session insert and has every other find its row, and no two draws
/// from a sequence return the same value (probed 2026-12-01 against SQL Server
/// 2019: a session waiting out another's check finds the row it inserted).
/// </summary>
[TestClass]
public sealed class ConcurrentMissingKeyTests
{
    public TestContext TestContext { get; set; } = null!;

    // Runs each session on a thread of its own, released together; the thread
    // pool, which the parallel test run keeps busy, would start them late.
    private static void AtOnce(int sessions, Action<int> session)
    {
        using var start = new Barrier(sessions);
        Exception? failure = null;
        var threads = Enumerable.Range(0, sessions).Select(index => new Thread(() =>
        {
            start.SignalAndWait();
            try
            {
                session(index);
            }
            catch (Exception exception)
            {
                _ = Interlocked.CompareExchange(ref failure, exception, null);
            }
        })).ToArray();
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();
        if (failure is not null)
            throw new AggregateException(failure);
    }

    private const string Upsert = """
        begin tran;
        if not exists (select 1 from t with (updlock, holdlock) where id = 50)
        begin
            insert t (id, v) values (50, @@spid);
            select 'inserted';
        end
        else
            select 'found';
        commit
        """;

    public static IEnumerable<object[]> Tables =>
    [
        ["create table t (id int not null primary key, v int)"],
        ["create table t (id int not null primary key, v int); insert t values (10, 0), (100, 0)"],
        ["create table t (id int not null primary key, v int); insert t values (10, 0), (20, 0)"],
        ["create table t (id int not null primary key, v int); insert t values (60, 0), (70, 0)"],
        ["create table t (id int not null primary key nonclustered, v int); insert t values (10, 0), (100, 0)"],
        ["create table t (id int not null, v int); create unique index ux on t (id); insert t values (10, 0), (100, 0)"],
        ["create table t (id int not null, v int); create unique clustered index ux on t (id); insert t values (10, 0), (100, 0)"],
    ];

    [TestMethod]
    [DynamicData(nameof(Tables))]
    public async Task SessionWaitingOutAnotherCheck_FindsItsRow(string table)
    {
        var simulation = new Simulation();
        _ = simulation.ExecuteNonQuery(table);
        using var first = simulation.CreateOpenConnection();
        using var second = simulation.CreateOpenConnection();
        _ = first.CreateCommand("begin tran; select 1 from t with (updlock, holdlock) where id = 50").ExecuteNonQuery();
        var waiting = await simulation.StartBlocked(second, Upsert, TestContext.CancellationToken);
        _ = first.CreateCommand("insert t (id, v) values (50, 1); commit").ExecuteNonQuery();
        CollectionAssert.AreEqual(new object?[] { "found" }, await waiting);
        AreEqual(1, simulation.ExecuteScalar("select count(*) from t where id = 50"));
    }

    [TestMethod]
    [DynamicData(nameof(Tables))]
    public async Task SessionWaitingOutAnotherRolledBackCheck_Inserts(string table)
    {
        var simulation = new Simulation();
        _ = simulation.ExecuteNonQuery(table);
        using var first = simulation.CreateOpenConnection();
        using var second = simulation.CreateOpenConnection();
        _ = first.CreateCommand("begin tran; select 1 from t with (updlock, holdlock) where id = 50; insert t (id, v) values (50, 1)").ExecuteNonQuery();
        var waiting = await simulation.StartBlocked(second, Upsert, TestContext.CancellationToken);
        _ = first.CreateCommand("rollback").ExecuteNonQuery();
        CollectionAssert.AreEqual(new object?[] { "inserted" }, await waiting);
        AreEqual(1, simulation.ExecuteScalar("select count(*) from t where id = 50"));
    }

    [TestMethod]
    [DataRow("begin tran; if not exists (select 1 from t with (updlock, holdlock) where id = 50) insert t (id, v) values (50, 1); commit", DisplayName = "IF NOT EXISTS")]
    [DataRow("declare @v int; begin tran; select @v = v from t with (updlock, holdlock) where id = 50; if @@rowcount = 0 insert t (id, v) values (50, 1); commit", DisplayName = "@@ROWCOUNT")]
    [DataRow("set transaction isolation level serializable; begin tran; if not exists (select 1 from t with (updlock) where id = 50) insert t (id, v) values (50, 1); commit", DisplayName = "SERIALIZABLE isolation")]
    [DataRow("begin tran; if not exists (select 1 from t with (updlock, serializable) where id = 50) insert t (id, v) values (50, 1); commit", DisplayName = "SERIALIZABLE hint")]
    public void ManySessionsRacing_InsertTheKeyOnce(string upsert)
    {
        for (var round = 0; round < 10; round++)
        {
            var simulation = new Simulation();
            _ = simulation.ExecuteNonQuery("create table t (id int not null primary key, v int); insert t values (10, 0), (100, 0)");
            var connections = Enumerable.Range(0, 8).Select(_ => simulation.CreateOpenConnection()).ToArray();
            try
            {
                AtOnce(connections.Length, session => _ = connections[session].CreateCommand(upsert).ExecuteNonQuery());
            }
            finally
            {
                foreach (var connection in connections)
                    connection.Dispose();
            }
            AreEqual(3, simulation.ExecuteScalar("select count(*) from t"));
        }
    }

    // --- NEXT VALUE FOR ---

    [TestMethod]
    [DataRow("create sequence s as int start with 1", "insert u (t) values (@t)", DisplayName = "column default")]
    [DataRow("create sequence s as int start with 1 no cache", "insert u (id, t) values (next value for s, @t)", DisplayName = "VALUES")]
    [DataRow("create sequence s as bigint start with -100 increment by 7 cache 3", "declare @n bigint = next value for s; insert u (id, t) values (@n, @t)", DisplayName = "variable")]
    [DataRow("create sequence s as int start with 1", "insert u (t) select @t from generate_series(1, 3)", DisplayName = "INSERT … SELECT")]
    [DataRow("create sequence s as decimal(20, 0) start with 1", "insert u (t) values (@t)", DisplayName = "decimal")]
    public void SessionsDrawingAtOnce_DrawEveryValueOnce(string sequence, string insert)
    {
        var simulation = new Simulation();
        simulation.ExecuteBatches(sequence, "create table u (id bigint not null primary key default (next value for s), t int)");
        const int Sessions = 8, Draws = 40;
        AtOnce(Sessions, session =>
        {
            using var connection = simulation.CreateOpenConnection();
            using var command = connection.CreateCommand(insert.Replace("@t", session.ToInvariantString(), StringComparison.Ordinal));
            for (var i = 0; i < Draws; i++)
                _ = command.ExecuteNonQuery();
        });
        var rows = (int)simulation.ExecuteScalar("select count(*) from u")!;
        AreEqual(rows, simulation.ExecuteScalar("select count(distinct id) from u"));
        AreEqual(rows, simulation.ExecuteScalar("select cast((max(id) - min(id)) / (select cast(increment as bigint) from sys.sequences where name = 's') + 1 as int) from u"));
        AreEqual(0, simulation.ExecuteScalar("select cast(is_exhausted as int) from sys.sequences where name = 's'"));
    }

    [TestMethod]
    public void SessionsTakingRangesAtOnce_TakeDisjointRanges()
    {
        var simulation = new Simulation();
        _ = simulation.ExecuteNonQuery("create sequence s as bigint start with 1; create table u (id bigint not null primary key)");
        AtOnce(8, _ =>
        {
            using var connection = simulation.CreateOpenConnection();
            using var command = connection.CreateCommand("declare @f sql_variant; exec sp_sequence_get_range 's', 5, @f output; insert u select cast(@f as bigint) + value from generate_series(0, 4); select next value for s");
            for (var i = 0; i < 20; i++)
                _ = command.ExecuteNonQuery();
        });
        AreEqual(800, simulation.ExecuteScalar("select count(*) from u"));
    }
}
