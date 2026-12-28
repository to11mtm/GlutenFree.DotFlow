// <copyright file="Commands.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Processes.Store;
using Processes.Types;

/// <summary>What an administrator does at the command line. It works before anybody can sign in.</summary>
internal static class Commands
{
    private const string Help = """
        Without a command, the server starts.

          system add <name> [--types a,b] [--may-publish]   Lets a system ask, and shows its key once. An old key stops working
          system remove <name>                              Switches a system off
          system list                                       Lists the systems
          types check <folder>                              Checks task types, without publishing them
        """;

    /// <summary>Runs a command.</summary>
    /// <param name="args">The command.</param>
    /// <param name="settings">The settings.</param>
    /// <param name="output">Where to write.</param>
    /// <returns>The exit code: 0 when it worked.</returns>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, Settings settings, TextWriter output)
    {
        if (args is ["types", "check", var folder])
        {
            return Check(folder, output);
        }

        if (args is not (["system", "list"] or ["system", "add" or "remove", _, ..]) || (args.Count > 2 && (args[2].StartsWith('-') || args[2].Length > 100)))
        {
            await output.WriteLineAsync(Help);
            return 1;
        }

        var database = settings.Database();
        await database.MigrateAsync();
        var (systems, now) = (new SystemStore(database), TimeProvider.System.GetUtcNow());
        if (args[1] == "list")
        {
            foreach (var system in await systems.ListAsync(settings.Tenant))
            {
                await output.WriteLineAsync($"{system.Name}  types: {(system.Types is null ? "all" : string.Join(", ", system.Types))}{(system.MayPublish ? "  may publish" : string.Empty)}");
            }

            return 0;
        }

        if (args[1] == "remove")
        {
            var there = await systems.RemoveAsync(settings.Tenant, args[2], now);
            await output.WriteLineAsync(there ? $"{args[2]} can't ask any more." : $"There is no system {args[2]}.");
            return there ? 0 : 1;
        }

        string[]? types = null;
        var mayPublish = false;
        for (var i = 3; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--may-publish":
                    mayPublish = true;
                    break;
                case "--types" when i + 1 < args.Count:
                    types = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;
                default:
                    await output.WriteLineAsync(Help);
                    return 1;
            }
        }

        await output.WriteLineAsync(await systems.AddAsync(settings.Tenant, args[2], types, mayPublish, now));
        await output.WriteLineAsync("Keep this key now. It can't be shown again.");
        return 0;
    }

    private static int Check(string folder, TextWriter output)
    {
        var wrong = false;
        foreach (var (name, source) in TypeFolder.Read(folder))
        {
            var problems = TypeCatalog.Check(source).Problems;
            wrong |= problems.Any(p => !p.IsWarning);
            output.WriteLine($"{name}: {(problems.Count == 0 ? "fine" : string.Empty)}");
            foreach (var problem in problems)
            {
                output.WriteLine($"  {(problem.IsWarning ? "warning" : "error")} {problem.Where}: {problem.Text}");
            }
        }

        return wrong ? 1 : 0;
    }
}
