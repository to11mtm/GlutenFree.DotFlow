// <copyright file="Cast.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Linq;
using Processes.Core;

/// <summary>People and tasks for the tests. The names are those of the mock-up.</summary>
internal static class Cast
{
    public static readonly PersonRef Anna = new("local", "anna");
    public static readonly PersonRef Tom = new("local", "tom");
    public static readonly PersonRef Priya = new("local", "priya");
    public static readonly PersonRef Lukas = new("local", "lukas");
    public static readonly PersonRef Sam = new("local", "sam");
    public static readonly GroupRef Approvers = new("ad", "release-approvers");
    public static readonly DateTimeOffset Start = new(2027, 1, 14, 9, 0, 0, TimeSpan.Zero);

    public static readonly Outcome[] YesOrNo = [new("approve", true), new("reject", false, NeedsReason: true)];

    public static TaskRules Rules(Asked first, AfterRejection? after = null) => new() { First = first, Outcomes = YesOrNo, AfterRejection = after ?? new EndIt() };

    public static Asked Ask(int? need, params PersonRef[] people) => new(Audience.Of(people), need, TimeSpan.FromDays(2));

    public static Actor As(PersonRef person, params PersonRef[] standsInFor) => new(new Seat(person, []), [.. standsInFor.Select(p => new Seat(p, []))]);

    public static Actor InGroup(PersonRef person, GroupRef group) => new(new Seat(person, [group]), []);
}
