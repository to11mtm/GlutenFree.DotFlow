// <copyright file="Demo.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.Demo;

using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Processes.Core;
using Processes.Store;

/// <summary>Everything that is needed to try this out with one command: sample people, the example types, and somebody who asks.</summary>
internal static class Demo
{
    /// <summary>Where answers to the pretended system arrive.</summary>
    public const string AnswerPath = "/demo/answer/";

    private const string Help = """
        demo [--again] [--port 5080]

          Starts with sample people and two tasks, on this computer only. Nothing has to be set up.
          --again    Begins from the start: what was done in the demo before is deleted
        """;

    private static readonly (string Id, string Name, string[] Groups)[] People =
    [
        ("anna", "Anna Berg (data owner, administrator)", ["data-owners", "administrators"]),
        ("tom", "Tom Weber (data owner, release approver)", ["data-owners", "release-approvers"]),
        ("priya", "Priya Nair (release approver)", ["release-approvers"]),
        ("sam", "Sam Okoro (developer, release approver)", ["release-approvers"]),
        ("lukas", "Lukas Brandt (steps in when data owners are late)", ["data-owner-deputies"]),
    ];

    /// <summary>Reads the command and prepares the settings.</summary>
    /// <param name="args">The command, from <c>demo</c>.</param>
    /// <param name="output">Where to write.</param>
    /// <returns>The settings; <c>null</c>: the command can't be read.</returns>
    public static Dictionary<string, string?>? Prepare(IReadOnlyList<string> args, TextWriter output)
    {
        var (port, again) = (5080, false);
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] == "--again")
            {
                again = true;
            }
            else if (args[i] == "--port" && i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and < 65536)
            {
                continue;
            }
            else
            {
                output.WriteLine(Help);
                return null;
            }
        }

        // A file of its own, so that a demo never touches a real one, whatever else is set.
        var file = Path.Combine(AppContext.BaseDirectory, "demo.db");
        if (again)
        {
            foreach (var old in new[] { file, file + "-wal", file + "-shm" })
            {
                File.Delete(old);
            }
        }

        var here = $"http://localhost:{port}";
        return new()
        {
            ["Urls"] = here,
            ["PublicUrl"] = here,
            ["Database:Kind"] = "sqlite",
            ["Database:File"] = file,
            ["Types:Folder"] = Path.Combine(AppContext.BaseDirectory, "examples", "types"),
            ["Answers:Allowed:0"] = here + AnswerPath,
            ["SignIn:None:Enabled"] = "true",
            ["SignIn:None:AllowRemote"] = "false",
            ["SignIn:Windows:Enabled"] = "false",
            ["Demo:People"] = "true",
            ["Demo:Caller"] = "true",
            ["Mail:Host"] = string.Empty,
            ["Logging:LogLevel:Default"] = "Error",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Error",
        };
    }

    /// <summary>Makes the sample people, once. What is changed about them later stays.</summary>
    /// <param name="database">The database.</param>
    /// <param name="tenant">Whose.</param>
    /// <param name="now">The time.</param>
    /// <returns>Whether they are new.</returns>
    public static async Task<bool> AddPeopleAsync(ProcessesDatabase database, string tenant, DateTimeOffset now)
    {
        var store = new PeopleStore(database, tenant);
        if ((await store.ListAsync(1)).Count > 0)
        {
            return false;
        }

        foreach (var (id, name, groups) in People)
        {
            await store.SaveAsync(new KnownPerson(new Seat(new PersonRef(SignInStore.Local, id), [.. groups.Select(g => new GroupRef(SignInStore.Local, g))]), name, null), now, "demo");
        }

        return true;
    }

    public static void MapDemo(this IEndpointRouteBuilder app) => app.MapPost(AnswerPath + "{token}", async (string token, HttpContext http, DemoCaller caller) => await caller.TakeAsync(token, http)).AllowAnonymous();
}
