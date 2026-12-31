// <copyright file="TaskTypeTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Processes.Core;
using Processes.Types;

/// <summary>Task types as they are written: what they mean, and that mistakes are named so that their author understands them.</summary>
public sealed class TaskTypeTests
{
    private const string Small = """
        {
          "name": "small", "title": "Small", "who": { "people": ["local:anna", "local:tom"] }, "within": "2d",
          "answers": [{ "key": "yes", "text": "Load {{n | number}}", "agrees": true }, { "key": "no", "text": "No", "agrees": false }]@,
          "examples": [{ "name": "One", "values": { "n": 1234, "boss": "local:priya" } }]
        }
        """;

    private const string Page = "input n number\ninput boss text\ntitle About {{n}}\ntext {{n | number}}";

    [Theory]
    [InlineData("2d", 48)]
    [InlineData("2d 6h", 54)]
    [InlineData("1.5h", 1.5)]
    [InlineData("90m", 1.5)]
    [InlineData("1d6h30m", 30.5)]
    public void Times(string text, double hours)
    {
        Names.TryTime(text, out var time).Should().BeTrue();
        time.TotalHours.Should().Be(hours);
    }

    [Theory]
    [InlineData("")]
    [InlineData("2")]
    [InlineData("0d")]
    [InlineData("-1d")]
    [InlineData("2 days")]
    [InlineData("6h 2d")]
    [InlineData("999999d")]
    [InlineData("1e5h")]
    public void WhatIsNoTime(string text) => Names.TryTime(text, out _).Should().BeFalse();

    [Theory]
    [InlineData("local:anna", true)]
    [InlineData("ad:S-1-5-21:1", true)]
    [InlineData("anna", false)]
    [InlineData(":anna", false)]
    [InlineData("local:", false)]
    [InlineData("Local:anna", false)]
    [InlineData("local:a\0", false)]
    [InlineData(null, false)]
    public void People(string? text, bool good)
    {
        Names.TryPerson(text, out var person).Should().Be(good);
        (person is null ? null : Names.Of(person)).Should().Be(good ? text : null);
    }

    [Fact]
    public void WithoutSettings_TheCarefulRulesApply()
    {
        var rules = Read().RulesFor(default);

        rules.NotTheAsker.Should().BeTrue();
        rules.AfterRejection.Should().Be(new EndIt());
        rules.SameSubject.Rule.Should().Be(SubjectRule.NotSaid);
        (rules.First.Need, rules.First.Within).Should().Be((1, TimeSpan.FromDays(2)));
    }

    [Fact]
    public void AllSettings_ArriveInTheRules()
    {
        var rules = Read(
            """
            , "need": "all", "notTheAsker": false, "refreshEvery": "7d", "recheckAnswers": true,
              "whenLate": { "alsoAsk": { "groups": ["ad:bosses"] }, "remindEvery": "12h" },
              "sameSubject": { "rule": "in-order", "waitForTheWork": true, "stopAfterRejection": true },
              "afterRejection": { "do": "ask-others", "levels": [{ "who": { "fromValue": "boss" }, "need": 1, "within": "1d" }] }
            """).RulesFor(JsonElement.Parse("""{ "boss": "local:priya" }"""));

        rules.First.Need.Should().BeNull("all");
        (rules.NotTheAsker, rules.RecheckAnswers, rules.RefreshEvery).Should().Be((false, true, TimeSpan.FromDays(7)));
        rules.Late.Should().Be(new WhenLate(Audience.Of(new GroupRef("ad", "bosses")), TimeSpan.FromHours(12)));
        rules.SameSubject.Should().Be(new SameSubject(SubjectRule.InOrder, true, true));
        rules.AfterRejection.Should().BeOfType<AskOthers>().Which.Levels.Should().Equal(new Asked(Audience.Of(Cast.Priya), 1, TimeSpan.FromDays(1)));
    }

    [Theory]
    [InlineData("""{ "do": "end" }""", typeof(EndIt))]
    [InlineData("""{ "outcome": "manual", "do": "end-as" }""", typeof(EndAs))]
    [InlineData("""{ "do": "keep-asking" }""", typeof(KeepAsking))]
    public void EveryRejectionRule(string json, Type type) => Read($", \"afterRejection\": {json}").RulesFor(default).AfterRejection.Should().BeOfType(type);

    [Fact]
    public void AButton_HasTheValuesInIt()
        => Read().Buttons(JsonElement.Parse("""{ "n": 1234 }""")).Should().Equal(new AnswerButton("yes", "Load 1,234", true, false), new AnswerButton("no", "No", false, false));

    // A misspelled setting would otherwise be ignored: "ned": 2 would let one person decide alone.
    [Theory]
    [InlineData(", \"ned\": 2", "ned")]
    [InlineData(", \"need\": \"both\"", "\"all\"")]
    [InlineData(", \"need\": 1, \"need\": 2", "need")]
    [InlineData(", \"afterRejection\": { \"do\": \"explode\" }", "ask-others")]
    [InlineData(", \"afterRejection\": { \"do\": \"end-as\" }", "\"outcome\" is missing")]
    [InlineData(", \"sameSubject\": {}", "rule")]
    [InlineData(", oops", "line 3")]
    public void WhatCantBeRead_IsNamed(string more, string says)
        => FluentActions.Invoking(() => Read(more)).Should().Throw<TypeException>().Which.Message.Should().Contain(says).And.NotContain("Processes.").And.NotContain(".NET");

    [Theory]
    [InlineData(", \"refreshEvery\": \"weekly\"", "refreshEvery")]
    [InlineData(", \"sameSubject\": { \"rule\": \"newest\" }", "newest-only")]
    [InlineData(", \"need\": 3", "only 2 are asked")]
    [InlineData(", \"need\": 0", "at least one")]
    [InlineData(", \"afterRejection\": { \"do\": \"ask-others\", \"levels\": [{ \"who\": { \"fromValue\": \"nobody\" }, \"within\": \"1d\" }] }", "nobody")]
    [InlineData(", \"afterRejection\": { \"do\": \"ask-others\", \"levels\": [{ \"who\": { \"people\": [\"anna\"] }, \"within\": \"1d\" }] }", "isn't a person")]
    public void WhatCantWork_IsFoundBeforeItIsPublished(string more, string says) => Read(more).Check().Should().Contain(p => !p.IsWarning && p.Text.Contains(says));

    [Fact]
    public void TheCheck_LooksAtPagePartsButtonsAndExamples()
    {
        var type = TaskType.Read(new TypeSource(
            Small.Replace("@", string.Empty, StringComparison.Ordinal).Replace("{{n | number}}", "{{m}}", StringComparison.Ordinal).Replace("1234", "\"many\"", StringComparison.Ordinal),
            "input n number\ntext {{x}}\nuse p y=n",
            new Dictionary<string, string> { ["p"] = "input y number\ntext {{z}}" }));

        type.Check().Select(p => p.Where).Should().Contain(["page line 2", "part p line 2", "answer yes", "example \"One\""]);
        Read().Check().Should().BeEmpty();
    }

    [Fact]
    public void WithoutExamples_ItCanBePublished_WithAWarning()
        => TaskType.Read(new TypeSource("""{ "name": "a", "title": "A", "who": { "groups": ["ad:x"] }, "within": "1d", "answers": [{ "key": "y", "text": "Y", "agrees": true }] }""", "text x", new Dictionary<string, string>()))
            .Check().Should().ContainSingle().Which.IsWarning.Should().BeTrue();

    [Fact]
    public void AFolder_GivesEachTypeOnlyThePartsItUses()
    {
        var folder = Directory.CreateTempSubdirectory("types-");
        try
        {
            void Write(string path, string text)
            {
                var file = new FileInfo(Path.Combine(folder.FullName, path));
                file.Directory!.Create();
                File.WriteAllText(file.FullName, text);
            }

            Write("parts/a.template", "input x text\n  use b x=x");
            Write("parts/b.template", "input x text\ntext {{x}}");
            Write("parts/c.template", "text never used");
            Write("one/type.json", "{}");
            Write("one/page.template", "section S\n  use a x='1'");
            Write("two/type.json", "{}");
            Write("two/page.template", "text used");
            Write("notes/readme.txt", "not a type");

            var types = TypeFolder.Read(folder.FullName);

            types.Select(t => (t.Folder, string.Join(",", t.Source.Parts.Keys.Order()))).Should().Equal(("one", "a,b"), ("two", string.Empty));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static TaskType Read(string more = "") => TaskType.Read(new TypeSource(Small.Replace("@", more, StringComparison.Ordinal), Page, new Dictionary<string, string>()));
}
