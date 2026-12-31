// <copyright file="TaskEventJsonTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Processes.Core;
using static Processes.Tests.Cast;

/// <summary>What was stored once can always be read. stored-events.json is what the first version wrote: add to it, never change it.</summary>
public sealed class TaskEventJsonTests
{
    private static readonly TaskRules Everything = new()
    {
        First = new Asked(new Audience([Anna], [Approvers]), 2, TimeSpan.FromDays(2)),
        Outcomes = YesOrNo,
        AfterRejection = new AskOthers([Ask(1, Priya)]),
        Late = new WhenLate(Audience.Of(Tom), TimeSpan.FromHours(12)),
        SameSubject = new SameSubject(SubjectRule.InOrder, true, true),
        RefreshEvery = TimeSpan.FromDays(7),
        RecheckAnswers = true,
    };

    private static readonly TaskEvent[] All =
    [
        new TaskCreated(Start, Sam, "release-approval", 3, Everything, "web-shop", 18, "sha256:00"),
        new TaskOpened(Start),
        new TaskAnswered(Start, Priya, Anna, "approve", "Fine", false),
        new TaskCommented(Start, Tom, "Größe geprüft"),
        new TaskHandedOver(Start, Priya, Anna, Tom),
        new TaskEscalated(Start, 2),
        new TaskPeopleRefreshed(Start, RefreshReason.PersonLeft, null, 4, Everything, [Anna]),
        new TaskAlsoAsked(Start, Audience.Of(Tom)),
        new TaskReminded(Start),
        new TaskDecided(Start, "approve", true),
        new TaskWorkFinished(Start),
        new TaskWithdrawn(Start, null, "not needed"),
        new TaskReplaced(Start, new Guid("11111111-2222-3333-4444-555555555555")),
        new TaskCallerTold(Start, TellResult.GivenUp, "The caller answered 404."),
    ];

    [Fact]
    public void StoredEvents_AreReadAsTheyWere()
    {
        var stored = JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "stored-events.json"))).EnumerateArray()
            .Select(e => TaskEventJson.Read(e.GetProperty("name").GetString()!, e.GetProperty("json").GetRawText())).ToList();

        stored.Should().BeEquivalentTo(All, o => o.WithStrictOrdering().RespectingRuntimeTypes());
        TaskEventJson.AllNames.Should().BeEquivalentTo(All.Select(e => TaskEventJson.Write(e).Name), "every event needs an example");
    }

    [Theory]
    [InlineData("end", typeof(EndIt))]
    [InlineData("keep-asking", typeof(KeepAsking))]
    [InlineData("end-as\",\"outcome\":\"x", typeof(EndAs))]
    public void EveryRejectionRule_CanBeRead(string text, Type type)
    {
        var json = """{"at":"2027-01-14T09:00:00+00:00","type":"t","typeVersion":1,"content":"c","rules":{"first":{"who":{"people":[],"groups":[]},"need":1,"within":"1.00:00:00"},"outcomes":[],"afterRejection":{"do":"@"}}}""";
        var created = (TaskCreated)TaskEventJson.Read("created", json.Replace("@", text, StringComparison.Ordinal));

        created.Rules.AfterRejection.Should().BeOfType(type);
        created.Rules.NotTheAsker.Should().BeTrue("what wasn't written has its default");
    }

    [Theory]
    [InlineData("invented", "{}")]
    [InlineData("opened", "null")]
    [InlineData("opened", "{")]
    public void WhatCantBeRead_IsAnError(string name, string json) => FluentActions.Invoking(() => TaskEventJson.Read(name, json)).Should().Throw<JsonException>();

    [Fact]
    public void AFingerprint_ChangesWithEverythingThatIsShown()
    {
        static string Of(string values, string template, params (string Name, string Text)[] parts) => Fingerprint.Of(Encoding.UTF8.GetBytes(values), template, parts.ToDictionary(p => p.Name, p => p.Text));
        var all = new List<string>
        {
            Of("{}", "text a"),
            Of("{ }", "text a"),
            Of("{}t", "ext a"),
            Of("{}", "text a", ("p", "x")),
            Of("{}", "text a", ("p", "y")),
            Of("{}", "text a", ("q", "x")),
            Of("{}", "text a", ("p", "x"), ("q", "x")),
        };

        all.Should().OnlyHaveUniqueItems().And.AllSatisfy(f => f.Should().MatchRegex("^sha256:[0-9a-f]{64}$"));
        Of("{}", "a", ("p", "1"), ("q", "2")).Should().Be(Of("{}", "a", ("q", "2"), ("p", "1")));
    }
}
