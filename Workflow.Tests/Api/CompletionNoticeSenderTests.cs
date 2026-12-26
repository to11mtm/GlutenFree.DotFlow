// <copyright file="CompletionNoticeSenderTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Workflow.Api.Execution;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>Plan 13, G6: when a notice is sent, and what happens when that fails. The time is the tests' own.</summary>
public sealed class CompletionNoticeSenderTests : IAsyncLifetime
{
    private const string Endpoint = "process";
    private const string Secret = "a-secret-for-the-tests";

    private readonly SqlitePersistenceProvider store = new(TestSqlite.InMemory());
    private readonly ConcurrentQueue<(string Id, string Timestamp, string Signature, string Body)> received = new();
    private Func<CancellationToken, Task<HttpResponseMessage>> answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    private DateTimeOffset now;

    private ICompletionNotices Notices => this.store.CompletionNotices!;

    public async Task InitializeAsync()
    {
        await this.store.InitializeAsync();
        var run = new ExecutionRecord(
            Guid.NewGuid(),
            await this.store.Workflows.CreateAsync(RunStarterTestsWorkflow()),
            ExecutionState.Pending,
            DateTimeOffset.UtcNow,
            Request: new RunRequest(Callback: Endpoint));
        await this.store.ExecutionHistory.AcceptExecutionAsync(run);
        await this.store.ExecutionHistory.EndExecutionAsync(run.ExecutionId, ExecutionState.Failed, DateTimeOffset.UtcNow, "boom");
        this.now = DateTimeOffset.UtcNow.AddSeconds(1);
    }

    public async Task DisposeAsync() => await this.store.DisposeAsync();

    [Fact]
    public async Task ADeliveredNotice_IsSignedAndNotSentAgain()
    {
        await this.Sender().SendDueAsync(Endpoint, this.now, default);
        await this.Sender().SendDueAsync(Endpoint, this.now.AddDays(1), default);

        var sent = this.received.Should().ContainSingle().Subject;
        sent.Body.Should().Contain("boom").And.Contain(sent.Id);
        sent.Timestamp.Should().Be(this.now.ToUnixTimeSeconds().ToString());
        sent.Signature.Should().Be(CompletionNoticeSender.Sign(Secret, sent.Timestamp, sent.Body));
        (await this.NoticeAsync()).State.Should().Be(CompletionNoticeState.Delivered);
    }

    [Fact]
    public void TheSignature_IsWhatTheDocumentationSays()
        => CompletionNoticeSender.Sign("key", "1700000000", "{}").Should().Be("v1=" + Convert.ToHexString(
            System.Security.Cryptography.HMACSHA256.HashData("key"u8, "1700000000.{}"u8)).ToLowerInvariant());

    [Fact]
    public async Task AReceiverThatIsDown_GetsTheSameNotice_WhenItIsBack()
    {
        this.answer = _ => throw new HttpRequestException("connection refused");
        await this.Sender().SendDueAsync(Endpoint, this.now, default);
        (await this.NoticeAsync()).LastError.Should().Be("connection refused");
        this.answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect));
        await this.Sender().SendDueAsync(Endpoint, this.now.AddSeconds(4), default);
        this.received.Should().ContainSingle("it is not due yet");
        await this.Sender().SendDueAsync(Endpoint, this.now.AddSeconds(5), default);
        (await this.NoticeAsync()).LastError.Should().Be("HTTP 302");

        this.answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        await this.Sender().SendDueAsync(Endpoint, this.now.AddSeconds(15), default);

        this.received.Select(r => (r.Id, r.Body)).Distinct().Should().ContainSingle();
        this.received.Should().HaveCount(3);
        (await this.NoticeAsync()).State.Should().Be(CompletionNoticeState.Delivered);
    }

    [Fact]
    public async Task ASenderThatDiesBeforeItReports_MeansTheNoticeIsSentAgain_WithTheSameId()
    {
        var dying = new Mock<ICompletionNotices>();
        dying.Setup(n => n.TakeDueAsync(It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string e, DateTimeOffset t, TimeSpan l, int c, CancellationToken ct) => this.Notices.TakeDueAsync(e, t, l, c, ct));
        dying.Setup(n => n.MarkDeliveredAsync(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        await this.Sender(dying.Object).SendDueAsync(Endpoint, this.now, default);

        await this.Sender().SendDueAsync(Endpoint, this.now.AddSeconds(59), default);
        this.received.Should().ContainSingle("the lease of the first sender isn't over");
        await this.Sender().SendDueAsync(Endpoint, this.now.AddSeconds(60), default);

        this.received.Should().HaveCount(2);
        this.received.Select(r => r.Id).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task AReceiverThatNeverAnswers_IsLeftAfterTenSeconds()
    {
        this.answer = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        };

        await this.Sender().SendDueAsync(Endpoint, this.now, default).WaitAsync(TimeSpan.FromSeconds(30));

        (await this.NoticeAsync()).LastError.Should().Be("No answer within 10 seconds");
    }

    [Fact]
    public async Task ItIsTriedForAWeek_LessAndLessOften_ThenGivenUp()
    {
        this.answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var pauses = new List<TimeSpan>();
        var time = this.now;
        var notice = await this.NoticeAsync();
        while (notice.State == CompletionNoticeState.Waiting)
        {
            await this.Sender().SendDueAsync(Endpoint, time, default);
            notice = await this.NoticeAsync();
            pauses.Add(notice.NextAttemptAt - time);
            time = notice.NextAttemptAt;
        }

        pauses.Take(11).Select(p => (int)Math.Round(p.TotalSeconds)).Should().Equal(5, 10, 20, 40, 80, 160, 320, 640, 1280, 2560, 3600);
        notice.State.Should().Be(CompletionNoticeState.GivenUp);
        this.received.Should().HaveCountGreaterThan(160);
        (time - notice.CreatedAt).Should().BeCloseTo(TimeSpan.FromDays(7), TimeSpan.FromHours(2));
    }

    [Theory]
    [InlineData("ftp://host/", Secret)]
    [InlineData("/relative", Secret)]
    [InlineData("https://host/", "short")]
    [InlineData("https://host/", "")]
    public void AnEndpointThatCannotWork_StopsTheServerAtItsStart(string url, string secret)
    {
        var options = new CompletionOptions { Endpoints = { [Endpoint] = new CompletionEndpoint { Url = url, Secret = secret } } };

        options.Invoking(o => o.ThrowIfInvalid()).Should().Throw<InvalidOperationException>().WithMessage($"*{Endpoint}*");
    }

    private static WorkflowDefinition RunStarterTestsWorkflow() => new(
        Guid.Empty,
        "notices",
        null,
        new Version(1, 0),
        LanguageExt.Arr<NodeDefinition>.Empty,
        LanguageExt.Arr<ConnectionDefinition>.Empty,
        LanguageExt.HashMap<string, VariableDefinition>.Empty);

    private async Task<CompletionNotice> NoticeAsync() => (await this.Notices.ListAsync(null, null, new Pagination(1, 10))).Items.Single();

    private CompletionNoticeSender Sender(ICompletionNotices? notices = null)
    {
        var http = new Mock<IHttpClientFactory>();
        http.Setup(h => h.CreateClient(CompletionNoticeSender.HttpClientName)).Returns(() => new HttpClient(new Receiver(this)));
        var options = new CompletionOptions { Endpoints = { [Endpoint] = new CompletionEndpoint { Url = "https://process.test/done", Secret = Secret } } };
        return new CompletionNoticeSender(notices ?? this.Notices, options, http.Object, NullLogger<CompletionNoticeSender>.Instance);
    }

    private sealed class Receiver(CompletionNoticeSenderTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string Header(string name) => request.Headers.GetValues(name).Single();
            test.received.Enqueue((
                Header(CompletionNoticeSender.NoticeIdHeader),
                Header(CompletionNoticeSender.TimestampHeader),
                Header(CompletionNoticeSender.SignatureHeader),
                await request.Content!.ReadAsStringAsync(cancellationToken)));
            return await test.answer(cancellationToken);
        }
    }
}
