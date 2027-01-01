// <copyright file="RunWaitStoreContract.Messages.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Plan 15a, T3: message sources, the messages that are kept, and the workflows they start.</summary>
public abstract partial class RunWaitStoreContract
{
    private IMessageSourceStore Sources => this.Provider.MessageSources!;

    private IMessageConnectionStore Connections => this.Provider.MessageConnections!;

    [Fact]
    public async Task ASource_IsSaved_ChangedAndDeleted_AndTheSettingsWin()
    {
        var id = "orders-" + Guid.NewGuid().ToString("N");
        var saved = new MessageSource(id, "webhook", new byte[] { 0, 255 }, Workflows: new[] { Guid.NewGuid(), Guid.NewGuid() });
        (await this.Sources.GetAsync(id)).Should().BeNull();
        (await this.Sources.SaveAsync(saved)).Should().BeTrue();
        (await this.Sources.GetAsync(id)).Should().BeEquivalentTo(saved);
        (await this.Sources.GetAsync(id.ToUpperInvariant())).Should().BeNull();

        var changed = new MessageSource(id, "webhook", new byte[] { 7 }, Enabled: false);
        (await this.Sources.SaveAsync(changed)).Should().BeTrue();
        (await this.Sources.ListAsync()).Single(s => s.Id == id).Should().BeEquivalentTo(changed);

        var fixedOne = changed with { FromSettings = true, Enabled = true };
        (await this.Sources.SaveAsync(fixedOne)).Should().BeTrue();
        (await this.Sources.SaveAsync(saved)).Should().BeFalse("the settings have it now");
        (await this.Sources.GetAsync(id)).Should().BeEquivalentTo(fixedOne);
        (await this.Sources.DeleteAsync(id, fromSettings: false)).Should().BeFalse();
        await this.Sources.KeepAsync(Message(id, "1", 0));
        (await this.Sources.DeleteAsync(id, fromSettings: true)).Should().BeTrue();
        (await this.Sources.GetAsync(id)).Should().BeNull();
        (await this.MessagesAsync(id)).Should().BeEmpty("its messages went with it");
    }

    [Fact]
    public async Task AConnection_IsSaved_ChangedAndDeleted_AndTheSettingsWin()
    {
        var id = "events-" + Guid.NewGuid().ToString("N");
        var saved = new MessageConnection(id, "nats", new byte[] { 0, 255 }, Workflows: new[] { Guid.NewGuid(), Guid.NewGuid() });
        (await this.Connections.GetAsync(id)).Should().BeNull();
        (await this.Connections.SaveAsync(saved)).Should().BeTrue();
        (await this.Connections.GetAsync(id)).Should().BeEquivalentTo(saved);
        (await this.Connections.GetAsync(id.ToUpperInvariant())).Should().BeNull();

        var changed = new MessageConnection(id, "aws", new byte[] { 7 });
        (await this.Connections.SaveAsync(changed)).Should().BeTrue();
        (await this.Connections.ListAsync()).Single(c => c.Id == id).Should().BeEquivalentTo(changed);

        var fixedOne = changed with { FromSettings = true };
        (await this.Connections.SaveAsync(fixedOne)).Should().BeTrue();
        (await this.Connections.SaveAsync(saved)).Should().BeFalse("the settings have it now");
        (await this.Connections.GetAsync(id)).Should().BeEquivalentTo(fixedOne);
        (await this.Connections.DeleteAsync(id, fromSettings: false)).Should().BeFalse();
        (await this.Connections.DeleteAsync(id, fromSettings: true)).Should().BeTrue();
        (await this.Connections.ListAsync()).Should().NotContain(c => c.Id == id);
    }

    [Fact]
    public async Task AConnectionThatSeveralServersAddAtOnce_IsThereOnce()
    {
        var id = "events-" + Guid.NewGuid().ToString("N");
        var saved = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => this.Connections.SaveAsync(new MessageConnection(id, "nats", new[] { (byte)i }, FromSettings: true))));
        saved.Should().OnlyContain(s => s);
        (await this.Connections.ListAsync()).Should().ContainSingle(c => c.Id == id);
    }

    [Fact]
    public async Task TheLastMessagesAreKept_AndThoseSetAsideLonger()
    {
        var (source, other) = ("s-" + Guid.NewGuid().ToString("N"), "s-" + Guid.NewGuid().ToString("N"));
        for (var i = 0; i < 8; i++)
        {
            await this.Sources.KeepAsync(Message(source, i == 6 ? null : "m" + i, i, i is 1 or 2 ? MessageOutcomes.SetAside : MessageOutcomes.Started));
        }

        await this.Sources.KeepAsync(Message(other, "m1", 0));
        (await this.Sources.CountSetAsideAsync())[source].Should().Be(2);
        (await this.Sources.CountSetAsideAsync()).Should().NotContainKey(other);

        await this.Sources.ForgetAsync(source, keep: 3, before: Now.AddMinutes(2));

        (await this.MessagesAsync(source)).Select(m => m.MessageId).Should().Equal("m7", null, "m5", "m2");
        (await this.MessagesAsync(source, onlySetAside: true)).Select(m => m.MessageId).Should().Equal("m2");
        (await this.MessagesAsync(other)).Should().ContainSingle();
        await this.Sources.ForgetAsync(other, keep: 3, before: Now.AddMinutes(-1));
        (await this.MessagesAsync(other)).Should().ContainSingle("there are fewer than may be kept");
    }

    [Fact]
    public async Task AMessageThatComesAgain_TakesThePlaceOfTheFirst()
    {
        var source = "s-" + Guid.NewGuid().ToString("N");
        var first = Message(source, "a", 0, MessageOutcomes.SetAside) with { Detail = "why" };
        await this.Sources.KeepAsync(first);
        (await this.Sources.GetMessageAsync(source, first.Id)).Should().BeEquivalentTo(first);
        (await this.Sources.FindMessageAsync(source, "a")).Should().BeEquivalentTo(first);
        (await this.Sources.GetMessageAsync("another", first.Id)).Should().BeNull();
        (await this.Sources.FindMessageAsync("another", "a")).Should().BeNull();
        await this.Sources.KeepAsync(Message(source, null, 1));
        await this.Sources.KeepAsync(Message(source, null, 2));

        await this.Sources.KeepAsync(Message(source, "a", 3));

        (await this.MessagesAsync(source)).Select(m => (m.MessageId, m.Outcome)).Should()
            .Equal(("a", MessageOutcomes.Started), (null, MessageOutcomes.Started), (null, MessageOutcomes.Started));
        (await this.Sources.DeleteMessageAsync(source, first.Id)).Should().BeFalse();
        var last = (await this.MessagesAsync(source))[0];
        (await this.Sources.DeleteMessageAsync("another", last.Id)).Should().BeFalse();
        (await this.Sources.DeleteMessageAsync(source, last.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task WorkflowsAreFoundByTheSourceThatStartsThem_AsTheyAreNow()
    {
        var (a, b) = ("s-" + Guid.NewGuid().ToString("N"), "s-" + Guid.NewGuid().ToString("N"));
        async Task<List<Guid>> OfAsync(string source)
            => (await this.Provider.Workflows.GetAllAsync(new WorkflowFilter(IsActive: true, MessageSource: source), new Pagination(1, 50))).Items.Select(w => w.Id).ToList();
        var workflow = StartedBy(a);
        var id = await this.Provider.Workflows.CreateAsync(workflow);
        var plain = await this.Provider.Workflows.CreateAsync(StartedBy(null));
        (await OfAsync(a)).Should().Equal(id);

        var updated = await this.Provider.Workflows.UpdateAsync(id, StartedBy(b) with { Id = id }, null);
        (await OfAsync(a)).Should().BeEmpty();
        (await OfAsync(b)).Should().Equal(id);
        await this.Provider.Workflows.DeleteAsync(id);
        (await OfAsync(b)).Should().BeEmpty("a deleted workflow isn't started");
        await this.Provider.Workflows.RestoreAsync(id);
        (await OfAsync(b)).Should().Equal(id);
        await this.Provider.Workflows.UpdateAsync(id, StartedBy(null) with { Id = id }, null);
        (await OfAsync(b)).Should().BeEmpty();
        updated.Id.Should().Be(id);
        plain.Should().NotBeEmpty();
    }

    [Fact]
    public async Task HowMessagesAnswerAType_IsKept_AndOnlyTheirSourceMayAnswer()
    {
        var type = "t-" + Guid.NewGuid().ToString("N");
        var rules = new[] { new AnswerRule("bank", "body.ref"), new AnswerRule("shop", "body.order", "body.kind === 'x'", "body.data", "body.ok", "!body.ok") };
        var saved = new WaitType(type, null, Array.Empty<WaitResponder>(), new[] { AnswerRule.WayOf("bank"), AnswerRule.WayOf("shop") }) { Answers = rules };
        await this.Types.SaveAsync(saved);
        (await this.Types.GetAsync(type))!.Answers.Should().Equal(rules);
        (await this.Types.ListAsync()).Single(t => t.Id == type).HasSameRulesAs(saved).Should().BeTrue();
        saved.HasSameRulesAs(saved with { Answers = rules.Take(1).ToList() }).Should().BeFalse();
        var run = await this.WaitAsync(type);

        (await this.Waits.SignalAsync(run, Node, Yes, Answerer.ByMessage("other"), Now)).Should().Be(SignalResult.NotAllowed);
        (await this.Waits.SignalAsync(run, Node, Yes, Admin, Now)).Should().Be(SignalResult.NotAllowed, "the type has no way through the API");
        (await this.Waits.SignalAsync(run, Node, Yes, Answerer.ByMessage("shop"), Now)).Should().Be(SignalResult.Stored);
        await this.Types.SaveAsync(saved with { Answers = Array.Empty<AnswerRule>() });
        (await this.Types.GetAsync(type))!.Answers.Should().BeEmpty();
    }

    private static SourceMessage Message(string source, string? id, int minute, string outcome = MessageOutcomes.Started)
        => new(Guid.NewGuid(), source, id, Now.AddMinutes(minute), outcome, null, new byte[] { 1, 0, 2 });

    private static WorkflowDefinition StartedBy(string? source)
    {
        var settings = source is null ? HashMap<string, JsonElement>.Empty : HashMap<string, JsonElement>.Empty.Add("source", JsonSerializer.SerializeToElement(source));
        return new WorkflowDefinition(
            Guid.NewGuid(),
            "messages " + source,
            null,
            new Version(1, 0),
            Arr.create(new NodeDefinition("m", source is null ? "x" : MessageTrigger.ModuleId, "m", settings)),
            Arr<ConnectionDefinition>.Empty,
            HashMap<string, VariableDefinition>.Empty);
    }

    private async Task<IReadOnlyList<SourceMessage>> MessagesAsync(string source, bool onlySetAside = false)
        => (await this.Sources.ListMessagesAsync(source, onlySetAside, new Pagination(1, 50))).Items;
}
