// <copyright file="CancelAuditTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api;

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Workflow.Api.Execution;
using Workflow.Core.Models;
using Workflow.Api.Observability;
using Workflow.Api.Webhooks;
using Workflow.Engine.Messages;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Plan 13, G2: a run isn't cancelled without a trace.</summary>
public sealed class CancelAuditTests : TestKit
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_run_is_cancelled_only_once_the_audit_row_is_written(bool auditWorks)
    {
        var run = Guid.NewGuid();
        var supervisor = this.Sys.ActorOf(Props.Create(() => new Supervisor(this.TestActor)));
        var history = new Mock<IExecutionHistoryRepository>();
        history.Setup(h => h.GetExecutionSummaryAsync(run, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExecutionRecord(run, Guid.NewGuid(), ExecutionState.Running, DateTimeOffset.UtcNow));
        var audit = new Mock<IAuditLog>();
        audit.Setup(a => a.RecordAsync(It.IsAny<AuditEntry>(), It.IsAny<CancellationToken>()))
            .Returns(auditWorks ? Task.CompletedTask : Task.FromException(new InvalidOperationException("audit store is down")));
        var service = new ActorWorkflowExecutionService(
            new WorkflowSupervisorActorRef(supervisor),
            Mock.Of<IWorkflowRepository>(),
            history.Object,
            Mock.Of<IWorkflowMetrics>(),
            NullLogger<ActorWorkflowExecutionService>.Instance,
            audit: audit.Object);

        var cancel = () => service.CancelAsync(run, new ChangeContext("ann", true));

        if (auditWorks)
        {
            (await cancel()).Should().BeTrue();
            this.ExpectMsg<CancelExecution>().Should().Be(new CancelExecution(run, "ann"));
        }
        else
        {
            await cancel.Should().ThrowAsync<InvalidOperationException>().WithMessage("audit store is down");
            this.ExpectNoMsg(TimeSpan.FromMilliseconds(300));
        }

        // Its values and nodes can be large, and say nothing about whether it can be cancelled.
        history.Verify(h => h.GetExecutionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
        history.Verify(h => h.GetNodeExecutionsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
        history.Verify(h => h.GetExecutionSummaryAsync(run, It.IsAny<CancellationToken>()), Times.Once());
    }

    private sealed class Supervisor : ReceiveActor
    {
        public Supervisor(IActorRef cancels)
        {
            this.Receive<GetWorkflowStatus>(_ => this.Sender.Tell(new Status.Failure(new InvalidOperationException("not found"))));
            this.Receive<CancelExecution>(cancels.Tell);
        }
    }
}
