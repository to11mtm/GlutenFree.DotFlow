// <copyright file="Refresher.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>Looks up again who decides, with the newest version of the type.</summary>
internal static class Refresher
{
    /// <summary>Looks up again who decides about a task.</summary>
    /// <param name="catalog">The types.</param>
    /// <param name="database">The database.</param>
    /// <param name="tenant">Whose.</param>
    /// <param name="task">The task.</param>
    /// <param name="values">Values that say who decides; <c>null</c>: those the task was made with.</param>
    /// <param name="reason">What caused it.</param>
    /// <param name="by">Who caused it.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What came of it.</returns>
    /// <exception cref="TypeException">The newest version can't be used with these values.</exception>
    public static async Task<ChangeResult> RefreshAsync(TypeCatalog catalog, ProcessesDatabase database, string tenant, StoredTask task, JsonElement? values, RefreshReason reason, PersonRef? by, DateTimeOffset now, CancellationToken ct)
    {
        var (type, version) = await catalog.CurrentAsync(tenant, task.Task.Type, ct) ?? throw new TypeException("This type isn't there any more.");
        var rules = type.RulesFor(values ?? JsonElement.Parse(task.Content));
        var known = new Dictionary<PersonRef, KnownPerson>();
        if (rules.RecheckAnswers && task.Task.Answers.Count > 0)
        {
            var who = Audience.Of([.. task.Task.Answers.Select(a => a.For).Distinct()]);
            known = (await new PeopleStore(database, tenant).OfAsync(who, 1000, true, ct)).ToDictionary(p => p.Seat.Person);
        }

        // Somebody whose groups aren't known keeps their answer as long as groups are asked: it isn't known that they left one.
        bool IsStillAsked(PersonRef person) => known.TryGetValue(person, out var them)
            ? !them.SwitchedOff && rules.First.Who.Includes(them.Seat)
            : rules.First.Who.People.Contains(person) || rules.First.Who.Groups.Count > 0;
        return await new TaskStore(database, tenant).ChangeAsync(task.Id, t => TaskDecisions.Refresh(t, rules, version, reason, by, IsStillAsked, now), now, ct);
    }
}
