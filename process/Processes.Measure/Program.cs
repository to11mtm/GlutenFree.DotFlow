// <copyright file="Program.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System.Diagnostics;
using System.Globalization;
using LinqToDB;
using LinqToDB.Data;
using Npgsql;
using Processes.Core;
using Processes.Store;
using Testcontainers.PostgreSql;
using TaskStatus = Processes.Core.TaskStatus;

// dotnet run -c Release --project process/Processes.Measure -- sqlite|postgres [how many old tasks]
var onPostgres = args is ["postgres", ..];
var old = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 200_000;
var folder = Directory.CreateTempSubdirectory("processes-measure-");
await using var container = onPostgres ? new PostgreSqlBuilder("postgres:16-alpine").Build() : null;
if (container is not null)
{
    await container.StartAsync();
}

var database = container is null ? ProcessesDatabase.Sqlite(Path.Combine(folder.FullName, "tasks.db")) : ProcessesDatabase.Postgres(container.GetConnectionString());
await database.MigrateAsync();
var store = new TaskStore(database, "a");
var work = new PendingWork(database);
var now = DateTimeOffset.UtcNow;
var people = Enumerable.Range(0, 200).Select(i => new PersonRef("local", $"p{i}")).ToArray();
var groups = Enumerable.Range(0, 20).Select(i => new GroupRef("ad", $"g{i}")).ToArray();
var rules = new TaskRules { First = new Asked(new Audience([people[0], people[1]], [groups[0]]), 2, TimeSpan.FromDays(2)), Outcomes = [new("approve", true), new("reject", false)] };

await SeedAsync();
Console.WriteLine($"{(onPostgres ? "Postgres" : "SQLite")}, {old:N0} tasks there, {old / 50:N0} of them open");

var made = new Stack<Guid>();
await OneAsync("create", 200, async i =>
{
    var task = New(i);
    await store.CreateAsync(task, now);
    made.Push(task.Id);
});
await OneAsync("answer, not enough yet", 100, _ => AnswerAsync(made.Peek(), made, people[0]));
var reader = new Actor(new Seat(people[5], [groups[1], groups[2]]), [new Seat(people[6], [groups[3]])]);
await OneAsync("inbox, first 50", 100, _ => store.InboxAsync(reader));
await OneAsync("inbox, how many", 100, _ => store.InboxCountAsync(reader));
await OneAsync("what I asked for", 100, _ => store.AskedByAsync(people[7]));
await OneAsync("what I answered", 100, _ => store.AnsweredByAsync(people[8]));
await OneAsync("read a task", 100, _ => store.ReadAsync(made.Peek()));
await OneAsync("look for work, none due", 100, _ => work.TakeDueAsync(100, TimeSpan.FromMinutes(1), now - TimeSpan.FromDays(9)));
await PlanAsync();
Console.WriteLine($"  inbox of the reader: {await store.InboxCountAsync(reader)} tasks");

foreach (var at in new[] { 1, 8, 32 })
{
    await ManyAsync("create", at, i => store.CreateAsync(New(i), now));
}

await ManyAsync("create and decide", 16, async i =>
{
    var task = New(i);
    await store.CreateAsync(task, now);
    await store.ChangeAsync(task.Id, t => TaskDecisions.Answer(t, As(people[0]), "approve", null, now), now);
    await store.ChangeAsync(task.Id, t => TaskDecisions.Answer(t, As(people[1]), "approve", null, now), now);
});

// Last, because now there are enough of them.
var taken = 0;
await OneAsync("take 100 messages", 15, async _ => taken += (await work.TakeMessagesAsync(TaskMessages.Mail, 100, TimeSpan.FromMinutes(1), now)).Count);
Console.WriteLine($"  messages taken: {taken}");

if (container is not null)
{
    NpgsqlConnection.ClearAllPools();
}

Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
folder.Delete(recursive: true);

NewTask New(int i) => new(Guid.CreateVersion7(), "dotflow", Guid.NewGuid().ToString("N"), "import-approval", 1, rules, $$"""{"rows":{{i}},"file":"prices.csv","sample":[{"name":"Garden chair","old":49,"new":54}]}""", "sha256:x", "Load 4,212 changed prices", "4,212 rows would change.") { AnswerTo = "secret" };

Actor As(PersonRef person) => new(new Seat(person, []), []);

Task AnswerAsync(Guid id, Stack<Guid> from, PersonRef who)
{
    from.Pop();
    return store.ChangeAsync(id, t => TaskDecisions.Answer(t, As(who), "approve", null, now), now);
}

// How the database gets the inbox. A time can be bad luck; a plan that reads everything isn't.
async Task PlanAsync()
{
    var spy = new Spy();
    await new TaskStore(database.Watched(spy), "a").InboxAsync(reader);
    var plan = await database.ReadAsync(db => db.QueryToListAsync(
        r => r.GetString(r.FieldCount - 1),
        (onPostgres ? "EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF) " : "EXPLAIN QUERY PLAN ") + spy.Text,
        spy.Parameters));
    Console.WriteLine("    " + string.Join("\n    ", plan));
}

async Task OneAsync(string what, int times, Func<int, Task> run)
{
    for (var i = 0; i < 5; i++)
    {
        await run(i);
    }

    var all = new List<double>();
    for (var i = 0; i < times; i++)
    {
        var from = Stopwatch.GetTimestamp();
        await run(i);
        all.Add(Stopwatch.GetElapsedTime(from).TotalMilliseconds);
    }

    all.Sort();
    Console.WriteLine($"  {what,-26} {all[all.Count / 2],7:N2} ms, slowest of 20 {all[all.Count * 95 / 100],7:N2} ms");
}

async Task ManyAsync(string what, int atOnce, Func<int, Task> run)
{
    var (count, from) = (0, Stopwatch.GetTimestamp());
    await Task.WhenAll(Enumerable.Range(0, atOnce).Select(_ => Task.Run(async () =>
    {
        while (Stopwatch.GetElapsedTime(from) < TimeSpan.FromSeconds(4))
        {
            await run(Interlocked.Increment(ref count));
        }
    })));
    Console.WriteLine($"  {what + $", {atOnce} at once",-26} {count / Stopwatch.GetElapsedTime(from).TotalSeconds,7:N0} a second");
}

// Written directly: making this many one by one would take longer than everything else.
async Task SeedAsync()
{
    var random = new Random(1);
    foreach (var part in Enumerable.Range(0, old).Chunk(20_000))
    {
        await database.WriteAsync(
            async db =>
            {
                var tasks = new List<TaskRow>();
                var who = new List<TaskPersonRow>();
                foreach (var i in part)
                {
                    var id = Guid.CreateVersion7(now - TimeSpan.FromMinutes(old - i)).ToString("N");
                    var (open, asker) = (i % 50 == 0, people[random.Next(200)]);
                    tasks.Add(new TaskRow { Id = id, Tenant = "a", Type = "import-approval", TypeVersion = 1, Status = (int)(open ? TaskStatus.Open : TaskStatus.Decided), Version = 3, NotTheAsker = true, AskerProvider = "local", AskerId = asker.Id, Title = "Load changed prices", Summary = "Rows would change.", CreatedAt = 1, DueAt = now.ToUnixTimeMilliseconds() + random.Next(100_000_000), NextAt = open ? now.ToUnixTimeMilliseconds() : null });
                    who.Add(new TaskPersonRow { Task = id, Role = TaskPersonRow.Answered, Provider = "local", Id = people[random.Next(200)].Id });
                    if (open)
                    {
                        who.Add(new TaskPersonRow { Task = id, Role = TaskPersonRow.Asked, Provider = "local", Id = people[random.Next(200)].Id });
                        who.Add(new TaskPersonRow { Task = id, Role = TaskPersonRow.AskedGroup, Provider = "ad", Id = groups[random.Next(20)].Id });
                    }
                }

                var how = new BulkCopyOptions { BulkCopyType = onPostgres ? BulkCopyType.ProviderSpecific : BulkCopyType.MultipleRows };
                await db.Tasks.BulkCopyAsync(how, tasks);
                await db.People.BulkCopyAsync(how, who);
                return 0;
            },
            default);
    }

    await database.ReadAsync(db => db.ExecuteAsync("ANALYZE"));
}

/// <summary>Remembers the last command.</summary>
internal sealed class Spy : LinqToDB.Interceptors.CommandInterceptor
{
    public string Text { get; private set; } = string.Empty;

    public DataParameter[] Parameters { get; private set; } = [];

    public override System.Data.Common.DbCommand CommandInitialized(LinqToDB.Interceptors.CommandEventData eventData, System.Data.Common.DbCommand command)
    {
        (this.Text, this.Parameters) = (command.CommandText, [.. command.Parameters.Cast<System.Data.Common.DbParameter>().Select(p => new DataParameter(p.ParameterName, p.Value))]);
        return command;
    }
}
