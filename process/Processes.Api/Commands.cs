// <copyright file="Commands.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Processes.Api.SignIn;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>What an administrator does at the command line. It works before anybody can sign in.</summary>
internal static class Commands
{
    private const string Help = """
        Without a command, the server starts.

          demo [--again] [--port 5080]                      Starts with sample people and tasks, to try it out
          system add <name> [--types a,b] [--may-publish]   Lets a system ask, and shows its key once. An old key stops working
          system remove <name>                              Switches a system off
          system list                                       Lists the systems
          types check <folder>                              Checks task types, without publishing them
          person set <local:anna> --name <name> [--email <address>] [--groups local:a,local:b]
          person erase <local:anna>                         Erases name, address and groups. What they decided stays
          person invite <local:anna>                        Makes a link with which they choose a password
          person list                                       Lists the people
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

        if (args is ["person", ..])
        {
            return await PersonAsync(args, settings, output);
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

    private static async Task<int> PersonAsync(IReadOnlyList<string> args, Settings settings, TextWriter output)
    {
        var options = new Dictionary<string, string>();
        for (var i = 3; i + 1 < args.Count && args[i] is "--name" or "--email" or "--groups"; i += 2)
        {
            options[args[i]] = args[i + 1];
        }

        PersonRef? person = null;
        var good = args is ["person", "list"]
            || (args is ["person", "erase" or "invite", var gone] && Names.TryPerson(gone, out person))
            || (args is ["person", "set", var who, ..] && Names.TryPerson(who, out person) && options.ContainsKey("--name") && args.Count == 3 + (options.Count * 2));
        var groups = options.GetValueOrDefault("--groups")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (!good || groups.Any(g => !Names.TryGroup(g, out _)) || (options.TryGetValue("--email", out var email) && !MimeKit.MailboxAddress.TryParse(email, out _)))
        {
            await output.WriteLineAsync(Help);
            return 1;
        }

        var database = settings.Database();
        await database.MigrateAsync();
        var people = new PeopleStore(database, settings.Tenant);
        switch (args[1])
        {
            case "list":
                foreach (var known in await people.ListAsync(1000))
                {
                    await output.WriteLineAsync($"{Names.Of(known.Seat.Person)}  {known.Name}  {known.Email}  {string.Join(',', known.Seat.Groups.Select(Names.Of))}{(known.SwitchedOff ? "  switched off" : string.Empty)}");
                }

                return 0;
            case "erase":
                var there = await people.EraseAsync(person!, TimeProvider.System.GetUtcNow());
                await output.WriteLineAsync(there ? "Erased." : "There is nobody with this id.");
                if (there && await new TaskStore(database, settings.Tenant).NamingAsync(person!, 1000) is { Count: > 0 } tasks)
                {
                    await output.WriteLineAsync($"{tasks.Count} open tasks still name them. Look up again who decides, on the page of each: {string.Join(' ', tasks.Take(20))}");
                }

                return there ? 0 : 1;
            default:
                if (await people.SaveAsync(
                    new KnownPerson(new Seat(person!, [.. groups.Select(g => Names.TryGroup(g, out var group) ? group : null).OfType<GroupRef>()]), options["--name"], options.GetValueOrDefault("--email")),
                    TimeProvider.System.GetUtcNow()))
                {
                    return 0;
                }

                await output.WriteLineAsync("Somebody with this id was erased. Use another one: whoever gets it would also get their history.");
                return 1;
            case "invite":
                if (person!.Provider != SignInStore.Local || !Passwords.IsName(person.Id) || await people.FindAsync(person) is not { SwitchedOff: false })
                {
                    await output.WriteLineAsync("There is nobody with this id who could have a password. Make them first: person set");
                    return 1;
                }

                var token = await new SignInStore(database).InviteAsync(settings.Tenant, person.Id, TimeProvider.System.GetUtcNow(), TimeSpan.FromDays(1), "command line");
                await output.WriteLineAsync(PeopleRoutes.Welcome(settings.PublicUrl ?? new Uri("http://localhost/"), token));
                await output.WriteLineAsync("With this link they choose a password, once and within a day. Put the server's address in front if PublicUrl isn't set.");
                return 0;
        }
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
