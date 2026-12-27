// <copyright file="JsonBodyBindingPanelTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Components;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Workflow.UI.Client.Api.Dtos;
using Workflow.UI.Client.Designer.Components;
using Workflow.UI.Client.Designer.State;
using Xunit;

/// <summary>References inside the JSON body of an HTTP request: checks, fixes, the picker and the "as written" switch.</summary>
public sealed class JsonBodyBindingPanelTests : TestContext
{
    private readonly DesignerDocument doc = new();
    private readonly CommandStack commands;

    public JsonBodyBindingPanelTests()
    {
        this.JSInterop.Mode = JSRuntimeMode.Loose;
        this.Services.AddSingleton(new Workflow.UI.Client.Scripts.State.ScriptStudioHandoff());
        this.Services.AddSingleton(new Workflow.UI.Client.Linq.State.LinqStudioHandoff());
        this.commands = new CommandStack(this.doc);
        PortDefinitionDto Port(string name) => new(name, name, "System.Object", null, false, null);
        this.doc.Nodes.Add(new DesignerNode { Id = "a", ModuleId = "m", Name = "A", Schema = new([], [Port("output")], []) });
        this.doc.Nodes.Add(new DesignerNode { Id = "b", ModuleId = "m", Name = "B", Schema = new([], [Port("output")], []) });
        this.doc.Nodes.Add(new DesignerNode
        {
            Id = "http",
            ModuleId = "builtin.http.request",
            Name = "Http",
            Schema = new(
                [Port("input")],
                [],
                [
                    new("body", "Body", "System.Object", null, false, null, "Json", null, true, "bodyAsWritten"),
                    new("bodyAsWritten", "As written", "System.Boolean", null, false, null, "Boolean", null),
                ]),
        });
        this.doc.Connections.Add(new DesignerConnection { SourceNodeId = "a", SourcePortName = "output", TargetNodeId = "http", TargetPortName = "input" });
        this.doc.Variables["count"] = Json("""{"name":"count","type":0,"initialValue":1}""");
    }

    private DesignerNode Http => this.doc.FindNode("http")!;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private IRenderedComponent<PropertiesPanel> Render(string body)
    {
        this.Http.Properties["body"] = Json(body);
        var selection = new SelectionState();
        selection.SelectNode("http");
        return this.RenderComponent<PropertiesPanel>(p => p
            .Add(x => x.Document, this.doc)
            .Add(x => x.Selection, selection)
            .Add(x => x.Commands, this.commands));
    }

    private static string Body(IRenderedComponent<PropertiesPanel> cut) => cut.Find("[data-prop=body] textarea").GetAttribute("value")!;

    [Fact]
    public void TheCheck_FindsUnknownAndNonUpstreamReferences_InsideObjectsAndLists()
    {
        this.Http.Properties["body"] = Json("""{"x":[{"y":"{{Variable.typo}}"},"{{b.output}}","{{ghost-1.output}}","{{a.output}} {{Variable.count}}"]}""");

        VariableLint.Validate(this.doc).Select(i => i.Message).Should().HaveCount(3)
            .And.Contain(m => m.Contains("typo")).And.Contain(m => m.Contains("isn't upstream")).And.Contain(m => m.Contains("'ghost-1'"));

        this.Http.Properties["bodyAsWritten"] = Json("true");
        VariableLint.Validate(this.doc).Should().BeEmpty();
    }

    [Theory]
    [InlineData("{{name}}", 1)]
    [InlineData("{{#items}}{{/items}}{{> x}}", 3)]
    [InlineData("{{input}} {{true}} {{Math.max(1, 2)}} {{/a/.test('b')}}", 0)]
    public void ATemplateForAnotherSystem_IsAnError(string text, int errors)
    {
        this.Http.Properties["body"] = JsonSerializer.SerializeToElement(new { a = new[] { text } });

        VariableLint.Validate(this.doc).Count(i => i.Severity == IssueSeverity.Error && i.Message.Contains("can't be filled in")).Should().Be(errors);
    }

    [Fact]
    public void EscapeAsLiteral_RewritesOnlyTheTexts_AndTheEditorShowsIt()
    {
        var cut = this.Render("""{"n":1.50,"t":["Hi {{name}}"]}""");

        cut.Find("[data-testid=escape-braces-body]").Click();

        Body(cut).Should().Be("""{"n":1.50,"t":["Hi \\{\\{name}}"]}""");
        cut.FindAll("[data-testid=unbound-body]").Should().BeEmpty();
    }

    [Fact]
    public void ViaVariable_RewritesTheTokenInsideTheObject()
    {
        var cut = this.Render("""{"t":["{{b.output}}"]}""");

        cut.Find("[data-testid=nonupstream-var-body-b]").Click();

        Body(cut).Should().Be("""{"t":["{{Variable.b_output}}"]}""");
        this.Http.Properties["body"].ValueKind.Should().Be(JsonValueKind.Object);
    }

    [Fact]
    public void RenamingAVariable_ReachesIntoTheObject()
    {
        this.Http.Properties["body"] = Json("""{"t":["{{Variable.count}}"]}""");

        this.commands.Execute(WorkflowVariables.RenameWithReferences(this.doc, "count", "total"));

        this.Http.Properties["body"].GetRawText().Should().Be("""{"t":["{{Variable.total}}"]}""");
        this.commands.Undo();
        this.Http.Properties["body"].GetRawText().Should().Be("""{"t":["{{Variable.count}}"]}""");
    }

    [Fact]
    public void ThePicker_InsertsAtTheCursor_AndTheBodyStaysAnObject()
    {
        const string body = """{"t":""}""";
        this.JSInterop.Setup<CodeEditor.EditorState?>("dotflowMonaco.readSelection", _ => true).SetResult(new(body, 6, 6));
        var cut = this.Render(body);

        cut.Find("[data-testid=token-btn-body]").Click();
        cut.FindAll("[data-testid=token-list-body] button").First(b => b.TextContent.Contains("count")).Click();

        var arguments = this.JSInterop.VerifyInvoke("dotflowMonaco.replaceRange").Arguments;
        arguments.Skip(1).Should().Equal(6, 6, "{{Variable.count}}");
        cut.FindAll("[data-testid=token-place-body]").Should().BeEmpty();
    }

    [Fact]
    public void ThePicker_SaysSo_WhenNoValueCanStandAtTheCursor()
    {
        const string body = """{"t":""}""";
        this.JSInterop.Setup<CodeEditor.EditorState?>("dotflowMonaco.readSelection", _ => true).SetResult(new(body, 0, 0));
        var cut = this.Render(body);

        cut.Find("[data-testid=token-btn-body]").Click();
        cut.FindAll("[data-testid=token-list-body] button").First(b => b.TextContent.Contains("count")).Click();

        this.JSInterop.VerifyNotInvoke("dotflowMonaco.replaceRange");
        cut.FindAll("[data-testid=token-place-body]").Should().ContainSingle();
        Body(cut).Should().Be(body);
    }

    [Fact]
    public void TheSwitch_TakesThePickerAndTheWarningsAway_BeforeItIsApplied()
    {
        var cut = this.Render("""{"t":"{{ghost.name}}"}""");
        cut.FindAll("[data-testid=unbound-body]").Should().ContainSingle();

        cut.Find("[data-testid=editor-bodyAsWritten]").Change(true);

        cut.FindAll("[data-testid=unbound-body]").Should().BeEmpty();
        cut.FindAll("[data-testid=token-btn-body]").Should().BeEmpty();
        cut.FindAll("[data-testid=exprb-btn-body]").Should().BeEmpty();
    }
}
