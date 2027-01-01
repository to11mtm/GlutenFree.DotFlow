// <copyright file="PropertiesPanelTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Components;

using System.Collections.Generic;
using System.Text.Json;
using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Workflow.UI.Client.Api.Dtos;
using Workflow.UI.Client.Designer.Components;
using Workflow.UI.Client.Designer.State;
using Workflow.UI.Client.Designer.State.Commands;
using Xunit;

/// <summary>
/// 🧪 Phase 3.3.b.3 — Properties panel + editor matrix + JSON-value + Monaco-fallback specs~ ✨.
/// </summary>
public sealed class PropertiesPanelTests : UiTestContext
{
    public PropertiesPanelTests()
    {
        this.JSInterop.Mode = JSRuntimeMode.Loose;
        this.Services.AddSingleton(new Workflow.UI.Client.Scripts.State.ScriptStudioHandoff());
        this.Services.AddSingleton(new Workflow.UI.Client.Linq.State.LinqStudioHandoff());
    }

    private static JsonElement El(string j) => JsonDocument.Parse(j).RootElement.Clone();

    private static ModulePropertyDefinitionDto Prop(
        string name,
        string editor,
        bool required = false,
        List<JsonElement>? allowed = null,
        bool templates = false)
        => new(name, name, "String", null, required, null, editor, allowed, templates);

    private static (DesignerDocument Doc, SelectionState Sel, CommandStack Cmd) Setup(ModuleSchemaDto schema)
    {
        var doc = new DesignerDocument();
        var node = new DesignerNode { Id = "n1", ModuleId = "m", Name = "N1", Schema = schema };
        doc.Nodes.Add(node);
        var sel = new SelectionState();
        sel.SelectNode("n1");
        return (doc, sel, new CommandStack(doc));
    }

    private IRenderedComponent<PropertiesPanel> Render(DesignerDocument doc, SelectionState sel, CommandStack cmd)
        => this.Render<PropertiesPanel>(p => p
            .Add(x => x.Document, doc)
            .Add(x => x.Selection, sel)
            .Add(x => x.Commands, cmd));

    private IRenderedComponent<PropertiesPanel> Render(
        DesignerDocument doc,
        SelectionState sel,
        CommandStack cmd,
        IReadOnlyCollection<string>? globals)
        => this.Render<PropertiesPanel>(p => p
            .Add(x => x.Document, doc)
            .Add(x => x.Selection, sel)
            .Add(x => x.Commands, cmd)
            .Add(x => x.GlobalVariableNames, globals));

    [Fact]
    public void BoundBadge_BecomesAWarningWhenTheBindingCannotResolve()
    {
        // V7.5 — a neutral "🔗 bound" badge on a token that will fail the node is worse than no
        // badge, because it implies everything is wired up.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", templates: true) });
        var (doc, sel, cmd) = Setup(schema);
        doc.FindNode("n1")!.Properties["url"] = El("\"{{Variable.typo}}\"");

        var cut = this.Render(doc, sel, cmd);

        cut.FindAll("[data-testid=bound-url]").Should().BeEmpty();
        cut.Find("[data-testid=unbound-url]").TextContent.Should().Contain("unresolved");
    }

    [Fact]
    public void BoundBadge_StaysNeutralWhenTheVariableIsDeclared()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", templates: true) });
        var (doc, sel, cmd) = Setup(schema);
        doc.Variables["host"] = El("""{ "name": "host", "type": 0, "initialValue": "x" }""");
        doc.FindNode("n1")!.Properties["url"] = El("\"{{Variable.host}}\"");

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=bound-url]").Should().NotBeNull();
        cut.FindAll("[data-testid=unbound-url]").Should().BeEmpty();
    }

    [Fact]
    public void EscapeQuickFix_IsOfferedWhenNothingInTheValueResolves()
    {
        // V7.4 — the migration case: a Mustache template pasted into a templated field would now
        // fail the node, so offer the escape.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", templates: true) });
        var (doc, sel, cmd) = Setup(schema);
        doc.FindNode("n1")!.Properties["url"] = El("\"Dear {{customer.name}}\"");

        var cut = this.Render(doc, sel, cmd);
        cut.Find("[data-testid=escape-braces-url]").Click();

        cut.Find("[data-testid=editor-url]").GetAttribute("value").Should().Be(@"Dear \{\{customer.name}}");
    }

    [Fact]
    public void EscapeQuickFix_IsWithheldWhenAnyBindingResolves()
    {
        // Escaping a value that also holds a working binding would silently break it.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", templates: true) });
        var (doc, sel, cmd) = Setup(schema);
        doc.Variables["host"] = El("""{ "name": "host", "type": 0, "initialValue": "x" }""");
        doc.FindNode("n1")!.Properties["url"] = El("\"{{Variable.host}}/{{customer.name}}\"");

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=unbound-url]").Should().NotBeNull(because: "one reference still can't resolve");
        cut.FindAll("[data-testid=escape-braces-url]").Should().BeEmpty();
    }

    [Fact]
    public void TokenPicker_ShowsGlobalsGroup_WithTheInterimCredentialWarning()
    {
        // V6 + V3.5: globals are referenceable at run time now, so the picker lists them — and
        // says plainly that they aren't safe for credentials yet.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", templates: true) });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd, new[] { "apiBaseUrl" });
        cut.Find("[data-testid=token-btn-url]").Click();

        var list = cut.Find("[data-testid=token-list-url]");
        list.TextContent.Should().Contain("Globals").And.Contain("apiBaseUrl");
        // Plan 08 shipped secret support: the warning now says to mark credentials Secret~
        cut.Find("[data-testid=globals-warning-url]").TextContent.Should().Contain("Mark credentials Secret");
    }

    [Fact]
    public void TokenPicker_WithoutGlobals_StillWorksAndHidesTheGroup()
    {
        // The variables API is optional — an unreachable store must not break the picker.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", templates: true) });
        var (doc, sel, cmd) = Setup(schema);
        doc.Variables["local"] = El("\"x\"");

        var cut = this.Render(doc, sel, cmd, globals: null);
        cut.Find("[data-testid=token-btn-url]").Click();

        var list = cut.Find("[data-testid=token-list-url]");
        list.TextContent.Should().Contain("local");
        list.TextContent.Should().NotContain("Globals");
        cut.FindAll("[data-testid=globals-warning-url]").Should().BeEmpty();
    }

    [Fact]
    public void GlobalToken_IsInsertable()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", templates: true) });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd, new[] { "apiBaseUrl" });
        cut.Find("[data-testid=token-btn-url]").Click();
        cut.FindAll(".df-token-list__item").First(b => b.TextContent.Contains("apiBaseUrl")).Click();

        cut.Find("[data-testid=editor-url]").GetAttribute("value").Should().Be("{{Variable.apiBaseUrl}}");
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("MultilineText")]
    [InlineData("Number")]
    [InlineData("Boolean")]
    [InlineData("Expression")]
    [InlineData("FilePath")]
    [InlineData("ConnectionString")]
    public void Panel_RendersEditor_PerEditorType(string editorType)
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("p", editorType) });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.FindAll("[data-testid=editor-p]").Should().NotBeEmpty();
    }

    [Fact]
    public void Property_Description_RendersTooltip_AndDefault()
    {
        // G3: description + default become the label tooltip, with an ⓘ affordance.
        var prop = new ModulePropertyDefinitionDto("mode", "Mode", "String", "How to write the file", false, El("\"overwrite\""), "Text", null);
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { prop });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        var info = cut.Find("[data-testid=info-mode]");
        info.GetAttribute("title").Should().Contain("How to write the file").And.Contain("Default: overwrite");
    }

    [Fact]
    public void Property_TallEditor_ShowsHelperLine()
    {
        var prop = new ModulePropertyDefinitionDto("body", "Body", "String", "Request payload template", false, null, "MultilineText", null);
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { prop });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=help-body]").TextContent.Should().Contain("Request payload template");
    }

    [Fact]
    public void Property_NoDescription_NoInfoOrHelper()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("p", "MultilineText") });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.FindAll("[data-testid=info-p]").Should().BeEmpty();
        cut.FindAll("[data-testid=help-p]").Should().BeEmpty();
    }

    [Fact]
    public void TokenPicker_InsertsVariableToken_AndShowsBoundBadge()
    {
        // G4: workflow variable + an upstream node output are pickable.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", templates: true) });
        var (doc, sel, cmd) = Setup(schema);
        doc.Variables["baseUrl"] = El("\"https://example.com\"");
        doc.Nodes.Add(new DesignerNode { Id = "up1", ModuleId = "builtin.log", Name = "Upstream", X = 0, Y = 0 });
        doc.Connections.Add(new DesignerConnection { SourceNodeId = "up1", SourcePortName = "output", TargetNodeId = "n1", TargetPortName = "input" });

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=token-btn-url]").Click();
        var list = cut.Find("[data-testid=token-list-url]");
        list.TextContent.Should().Contain("baseUrl").And.Contain("Upstream · output");

        // Pick the variable → token inserted into the buffer, badge appears.
        cut.FindAll(".df-token-list__item").First(b => b.TextContent.Contains("baseUrl")).Click();
        cut.Find("[data-testid=editor-url]").GetAttribute("value").Should().Be("{{Variable.baseUrl}}");
        cut.FindAll("[data-testid=bound-url]").Should().ContainSingle();
    }

    [Fact]
    public void OutputsStrip_ListsPorts_AndReflectsMergedMode()
    {
        // G6: the strip shows current output ports and updates when output mode changes.
        var schema = new ModuleSchemaDto(
            new(),
            new List<PortDefinitionDto>
            {
                new("body", "Body", "object", "Response payload", false, null),
                new("statusCode", "Status", "int", null, false, null),
            },
            new List<ModulePropertyDefinitionDto>());
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        var strip = cut.Find("[data-testid=outputs-strip]");
        strip.TextContent.Should().Contain("body").And.Contain("statusCode");

        cut.Find("[data-testid=output-mode]").Change("merged");
        cut.Find("[data-testid=outputs-strip]").TextContent.Trim().Should().Be("output");
    }

    [Fact]
    public void Modal_OpensEditsApplies_AsOneCommand()
    {
        // G5: the expand modal shares the panel buffer; Apply commits via the same command path.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text") });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=expand-editor]").Click();
        cut.Find("[data-testid=node-modal]").Should().NotBeNull();

        // Edit inside the modal (second rendered editor for the property), then apply.
        cut.FindAll("[data-testid=editor-url]")[^1].Input("https://example.com");
        cut.Find("[data-testid=modal-apply]").Click();

        cut.FindAll("[data-testid=node-modal]").Should().BeEmpty(because: "apply closes the modal~ 🪟");
        JsonValues.ToText(doc.FindNode("n1")!.Properties["url"]).Should().Be("https://example.com");
        cmd.CanUndo.Should().BeTrue();
    }

    [Fact]
    public void Modal_Cancel_DiscardsBufferedEdits()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text") });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);
        cut.Find("[data-testid=expand-editor]").Click();
        cut.FindAll("[data-testid=editor-url]")[^1].Input("discard-me");
        cut.Find("[data-testid=modal-cancel]").Click();

        cut.FindAll("[data-testid=node-modal]").Should().BeEmpty();
        doc.FindNode("n1")!.Properties.Should().NotContainKey("url");
        // The panel buffer was re-seeded — the panel editor shows the original (empty) value.
        cut.Find("[data-testid=editor-url]").GetAttribute("value").Should().BeNullOrEmpty();
    }

    [Fact]
    public void ExpressionBuilder_BuildsComparison_AndApplies()
    {
        // G8: the ƒx modal builds {{Variable.x > 5}} from the source/operator/value pickers.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("condition", "Expression", templates: true) });
        var (doc, sel, cmd) = Setup(schema);
        doc.Variables["count"] = El("1");

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=exprb-btn-condition]").Click();
        cut.Find("[data-testid=exprb-condition]").Should().NotBeNull();

        cut.Find("[data-testid=exprb-source-condition]").Change("{{Variable.count}}");
        cut.Find("[data-testid=exprb-op-condition]").Change(">");
        cut.Find("[data-testid=exprb-value-condition]").Input("5");
        cut.Find("[data-testid=exprb-insert-condition]").Click();

        cut.Find("[data-testid=exprb-text-condition]").GetAttribute("value").Should().Be("{{Variable.count > 5}}");

        // Apply writes the buffer value; the panel editor reflects it.
        cut.Find("[data-testid=exprb-apply-condition]").Click();
        cut.FindAll("[data-testid=exprb-condition]").Should().BeEmpty(because: "apply closes the builder~ ƒx");
        cut.Find("[data-testid=editor-condition]").GetAttribute("value").Should().Be("{{Variable.count > 5}}");
    }

    [Fact]
    public void ExpressionBuilder_FollowsTheSchemaFlag_NotTheEditorType()
    {
        // V4: the ƒx breakout and {{x}} picker are driven by the module schema's
        // SupportsTemplates flag — the same flag the engine uses to decide what to expand.
        // Round 2 keyed this off the editor type instead, which is how the designer ended up
        // inviting bindings into fields the engine never resolved.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto>
        {
            Prop("condition", "Expression", templates: true),
            Prop("path", "FilePath", templates: true),
            Prop("url", "Text", templates: true),
            Prop("sql", "Text"),
            Prop("enabled", "Boolean"),
        });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.FindAll("[data-testid=exprb-btn-path]").Should().ContainSingle();
        cut.FindAll("[data-testid=exprb-btn-url]").Should().ContainSingle();
        cut.FindAll("[data-testid=exprb-btn-sql]").Should()
            .BeEmpty(because: "a Text field that hasn't opted in must not advertise bindings the engine ignores~");
        cut.FindAll("[data-testid=exprb-btn-enabled]").Should().BeEmpty(because: "booleans don't take templates~");

        cut.Find("[data-testid=exprb-btn-path]").Click();
        cut.Find("[data-testid=exprb-path]").TextContent.Should().Contain("{{Variable.count}}").And.Contain("Hints");
    }

    [Fact]
    public void SqlParams_AddInsertsPlaceholder_AndApplyCommits()
    {
        // G9: DB-shaped node (Code query + Json parameters) gets the 🛡️ builder.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto>
        {
            new("query", "Query (SQL)", "String", "Verbatim SELECT SQL", true, null, "Code", null),
            new("parameters", "Parameters", "Object", "Named SQL parameters", false, null, "Json", null),
        });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=sqlparams-btn]").Click();
        cut.Find("[data-testid=sqlparams-modal]").Should().NotBeNull();

        cut.Find("[data-testid=sqlparam-name]").Input("@id");
        cut.Find("[data-testid=sqlparam-value]").Input("42");
        cut.Find("[data-testid=sqlparam-add]").Click();

        // Listed with sanitized name; close + apply commits both properties.
        cut.Find("[data-testid=sqlparam-id]").TextContent.Should().Contain("@id").And.Contain("42");
        cut.Find("[data-testid=sqlparams-close]").Click();
        cut.Find("[data-testid=apply]").Click();

        var node = doc.FindNode("n1")!;
        JsonValues.ToText(node.Properties["query"]).Should().Contain("@id");
        node.Properties["parameters"].GetProperty("id").GetInt32().Should().Be(42);
    }

    [Fact]
    public void SqlParams_AccessibleFromExpandedModal()
    {
        // G9 follow-up: the 🛡️ builder is reachable from the ⤢ Expand modal too.
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto>
        {
            new("query", "Query (SQL)", "String", null, true, null, "Code", null),
            new("parameters", "Parameters", "Object", null, false, null, "Json", null),
        });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=expand-editor]").Click();
        cut.Find("[data-testid=modal-sqlparams-btn]").Click();

        // Both modals coexist; the SQL-params one is on top and fully functional.
        cut.Find("[data-testid=node-modal]").Should().NotBeNull();
        cut.Find("[data-testid=sqlparams-modal]").ClassList.Should().Contain("df-modal-backdrop--top");

        cut.Find("[data-testid=sqlparam-name]").Input("id");
        cut.Find("[data-testid=sqlparam-value]").Input("7");
        cut.Find("[data-testid=sqlparam-add]").Click();
        cut.Find("[data-testid=sqlparams-close]").Click();

        // Apply from the expanded modal commits both buffered properties.
        cut.Find("[data-testid=modal-apply]").Click();
        var node = doc.FindNode("n1")!;
        JsonValues.ToText(node.Properties["query"]).Should().Contain("@id");
        node.Properties["parameters"].GetProperty("id").GetInt32().Should().Be(7);
    }

    [Fact]
    public void SqlParams_BindFromInput_FillsValueAndName_ShowsBadge()
    {
        // G9b: the "bind from" picker fills the value with a {{token}} (+ suggested name),
        // and the row shows a 🔗 badge — the intuitive path to "use an input as a parameter".
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto>
        {
            new("query", "Query (SQL)", "String", null, true, null, "Code", null),
            new("parameters", "Parameters", "Object", null, false, null, "Json", null),
        });
        var (doc, sel, cmd) = Setup(schema);
        doc.Nodes.Add(new DesignerNode { Id = "http-1", ModuleId = "builtin.log", Name = "Fetch", X = 0, Y = 0 });
        doc.Connections.Add(new DesignerConnection { SourceNodeId = "http-1", SourcePortName = "output", TargetNodeId = "n1", TargetPortName = "input" });

        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=sqlparams-btn]").Click();
        cut.Find("[data-testid=sqlparam-bind-source]").Change("{{http-1.output}}");

        cut.Find("[data-testid=sqlparam-value]").GetAttribute("value").Should().Be("{{http-1.output}}");
        cut.Find("[data-testid=sqlparam-name]").GetAttribute("value").Should().Be("output", because: "a name is suggested from the token~");

        cut.Find("[data-testid=sqlparam-add]").Click();
        cut.Find("[data-testid=sqlparam-bound-output]").TextContent.Should().Contain("bound");

        // Apply commits the token as the parameter value (resolved server-side at run time).
        cut.Find("[data-testid=sqlparams-close]").Click();
        cut.Find("[data-testid=apply]").Click();
        doc.FindNode("n1")!.Properties["parameters"].GetProperty("output").GetString().Should().Be("{{http-1.output}}");
    }

    [Fact]
    public void SqlParams_Button_AbsentOnNonSqlNodes()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text") });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.FindAll("[data-testid=sqlparams-btn]").Should().BeEmpty();
    }

    [Fact]
    public void TokenPicker_Hidden_WhenNoOptions()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text") });
        var (doc, sel, cmd) = Setup(schema); // no variables, no upstream nodes

        var cut = this.Render(doc, sel, cmd);

        cut.FindAll("[data-testid=token-btn-url]").Should().BeEmpty();
    }

    [Fact]
    public void Dropdown_UsesAllowedValues()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto>
        {
            Prop("method", "Dropdown", allowed: new List<JsonElement> { El("\"GET\""), El("\"POST\"") }),
        });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.Markup.Should().Contain("GET").And.Contain("POST");
    }

    [Fact]
    public void AnAddressForAnAnswer_OffersTheWaitsOfTheWorkflow_ByName()
    {
        var (doc, sel, cmd) = Setup(new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("for", "Text", required: true) }));
        var address = new DesignerNode { Id = "address", ModuleId = SignalAddresses.ModuleId, Name = "Address", Schema = doc.Nodes[0].Schema };
        address.Properties["for"] = El("\"gone\"");
        doc.Nodes.Add(address);
        doc.Nodes.Add(new DesignerNode { Id = "w1", ModuleId = "builtin.wait", Name = "Approval" });
        doc.Nodes.Add(new DesignerNode { Id = "w2", ModuleId = "builtin.wait", Name = "Payment" });
        doc.Nodes.Add(new DesignerNode { Id = "w3", ModuleId = "builtin.wait", Name = "Payment" });
        sel.SelectNode("address");

        var cut = this.Render(doc, sel, cmd);

        cut.FindAll("[data-testid=editor-for] option").Select(o => (o.GetAttribute("value"), o.TextContent)).Should().Equal(
            (string.Empty, "— choose —"), ("w1", "Approval"), ("w2", "Payment (w2)"), ("w3", "Payment (w3)"), ("gone", "⚠ gone (not there)"));
    }

    [Fact]
    public void AWait_OffersTheTypesOfTheServer_OrATextWhenThereAreNone()
    {
        var (doc, sel, cmd) = Setup(new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("type", "Text") }));
        var wait = new DesignerNode { Id = "wait", ModuleId = "builtin.wait", Name = "Wait", Schema = doc.Nodes[0].Schema };
        doc.Nodes.Add(wait);
        sel.SelectNode("wait");
        List<Workflow.UI.Client.Api.WaitTypeDto> types = [new("payment", "Payment", [], [], ["api"], true, 0), new("refund", null, [], [], ["api"], false, 0)];
        IRenderedComponent<PropertiesPanel> Panel(List<Workflow.UI.Client.Api.WaitTypeDto>? known) => this.Render<PropertiesPanel>(p => p
            .Add(x => x.Document, doc).Add(x => x.Selection, sel).Add(x => x.Commands, cmd).Add(x => x.WaitTypes, known));

        Panel(types).FindAll("[data-testid=editor-type] option").Select(o => (o.GetAttribute("value"), o.TextContent)).Should().Equal(
            (string.Empty, "— none —"), ("payment", "Payment (payment)"), ("refund", "refund"));
        wait.ModuleId = SignalAddresses.ApprovalModuleId;
        Panel(types).FindAll("[data-testid=editor-type] option").Should().HaveCount(3, "an approval has a type too");
        Panel(null).Find("[data-testid=editor-type]").TagName.Should().Be("INPUT");
        Panel([]).Find("[data-testid=editor-type]").TagName.Should().Be("INPUT");
    }

    [Fact]
    public void AMessageStep_OffersTheSourcesOfTheServer()
    {
        var (doc, sel, cmd) = Setup(new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("source", "Text", required: true) }));
        doc.Nodes.Add(new DesignerNode { Id = "m", ModuleId = SignalAddresses.MessageModuleId, Name = "Message", Schema = doc.Nodes[0].Schema });
        sel.SelectNode("m");
        IRenderedComponent<PropertiesPanel> Panel(List<string>? known) => this.Render<PropertiesPanel>(p => p
            .Add(x => x.Document, doc).Add(x => x.Selection, sel).Add(x => x.Commands, cmd).Add(x => x.MessageSources, known));

        Panel(["bank", "orders"]).FindAll("[data-testid=editor-source] option").Select(o => o.GetAttribute("value")).Should().Equal(string.Empty, "bank", "orders");
        Panel(null).Find("[data-testid=editor-source]").TagName.Should().Be("INPUT");
    }

    [Fact]
    public void AnApproval_OffersTheConnectionsOfTheServer()
    {
        var (doc, sel, cmd) = Setup(new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("connection", "Text") }));
        var node = new DesignerNode { Id = "ask", ModuleId = SignalAddresses.ApprovalModuleId, Name = "Ask", Schema = doc.Nodes[0].Schema };
        node.Properties["askBy"] = El("\"nats\"");
        doc.Nodes.Add(node);
        sel.SelectNode("ask");
        IRenderedComponent<PropertiesPanel> Panel(List<Workflow.UI.Client.Api.MessageConnectionDto>? known) => this.Render<PropertiesPanel>(p => p
            .Add(x => x.Document, doc).Add(x => x.Selection, sel).Add(x => x.Commands, cmd).Add(x => x.MessageConnections, known));

        Panel([new("events", "nats", false)]).FindAll("[data-testid=editor-connection] option").Select(o => (o.GetAttribute("value"), o.TextContent)).Should().Equal((string.Empty, "— none —"), ("events", "events (nats)"));
        Panel(null).Find("[data-testid=editor-connection]").TagName.Should().Be("INPUT");
    }

    [Theory]
    [InlineData("none", "question")]
    [InlineData("http", "question,url,bearerToken,headers,remindAfter")]
    [InlineData("nats", "question,remindAfter,connection,sendTo")]
    [InlineData("task", "question,url,bearerToken,taskType,askedBy")]
    public void AnApproval_ShowsOnlyWhatItsWayOfAskingNeeds(string askBy, string shown)
    {
        var all = new[] { "question", "url", "bearerToken", "headers", "taskType", "askedBy", "remindAfter", "connection", "sendTo" };
        var (doc, sel, cmd) = Setup(new ModuleSchemaDto(new(), new(), all.Select(n => Prop(n, "Text")).ToList()));
        var node = new DesignerNode { Id = "ask", ModuleId = SignalAddresses.ApprovalModuleId, Name = "Ask", Schema = doc.Nodes[0].Schema };
        node.Properties["askBy"] = El($"\"{askBy}\"");
        doc.Nodes.Add(node);
        sel.SelectNode("ask");

        var cut = this.Render(doc, sel, cmd);

        all.Where(n => cut.FindAll($"[data-testid=editor-{n}]").Count > 0).Should().Equal(shown.Split(','));
    }

    [Fact]
    public void Required_EmptyShowsError()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text", required: true) });
        var (doc, sel, cmd) = Setup(schema);

        var cut = this.Render(doc, sel, cmd);

        cut.FindAll("[data-testid=error-url]").Should().NotBeEmpty();
    }

    [Fact]
    public void Apply_ProducesSingleEditCommand_UndoRestores()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto> { Prop("url", "Text") });
        var (doc, sel, cmd) = Setup(schema);
        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=editor-url]").Input("https://api.example.com");
        cut.Find("[data-testid=apply]").Click();

        doc.FindNode("n1")!.Properties["url"].GetString().Should().Be("https://api.example.com");

        cmd.Undo();
        doc.FindNode("n1")!.Properties.ContainsKey("url").Should().BeFalse();
    }

    [Fact]
    public void Rename_ViaHeader_UsesRenameCommand()
    {
        var schema = new ModuleSchemaDto(new(), new(), new List<ModulePropertyDefinitionDto>());
        var (doc, sel, cmd) = Setup(schema);
        var cut = this.Render(doc, sel, cmd);

        cut.Find("[data-testid=prop-name]").Change("My HTTP node");
        cut.Find("[data-testid=apply]").Click();

        doc.FindNode("n1")!.Name.Should().Be("My HTTP node");
    }

    [Fact]
    public void MultiSelect_ShowsSummaryOnly()
    {
        var doc = new DesignerDocument();
        doc.Nodes.Add(new DesignerNode { Id = "a", ModuleId = "m", Name = "A" });
        doc.Nodes.Add(new DesignerNode { Id = "b", ModuleId = "m", Name = "B" });
        var sel = new SelectionState();
        sel.SetNodes(new[] { "a", "b" });

        var cut = this.Render(doc, sel, new CommandStack(doc));

        cut.Markup.Should().Contain("2 nodes selected");
    }

    [Fact]
    public void NoSelection_ShowsWorkflowMeta_AndAppliesEdit()
    {
        var doc = new DesignerDocument { Name = "wf" };
        var sel = new SelectionState();
        var cmd = new CommandStack(doc);

        var cut = this.Render(doc, sel, cmd);
        cut.Find("[data-testid=wf-name]").Change("Renamed WF");
        cut.Find("[data-testid=wf-apply]").Click();

        doc.Name.Should().Be("Renamed WF");
    }

    [Fact]
    public void WorkflowMeta_ResumeOnFailover_LoadsChangesAndSavesAsOneUndoableEdit()
    {
        var doc = new DesignerDocument { Name = "wf", ResumeOnFailover = true };
        var sel = new SelectionState();
        var cmd = new CommandStack(doc);

        var cut = this.Render(doc, sel, cmd);
        cut.Find("[data-testid=wf-resume-on-failover]").HasAttribute("checked").Should().BeTrue();

        cut.Find("[data-testid=wf-resume-on-failover]").Change(false);
        cut.Find("[data-testid=wf-apply]").Click();

        doc.ResumeOnFailover.Should().BeFalse();
        cmd.IsDirty.Should().BeTrue();

        cmd.Undo();

        doc.ResumeOnFailover.Should().BeTrue();
    }

    [Fact]
    public void CodeEditor_MonacoLoadFails_UsesTextareaFallback()
    {
        // Loose JS interop returns default(false) for the Monaco create call → textarea stays.
        var cut = this.Render<CodeEditor>(p => p
            .Add(x => x.Value, "return 1;")
            .Add(x => x.Language, "javascript"));

        cut.FindAll("[data-testid=code-textarea]").Should().NotBeEmpty();
    }

    [Fact]
    public void LinqNode_OpenInStudio_StagesHandoff_AndNavigates()
    {
        // L3: a linq node offers the studio breakout; clicking stages the round-trip request~
        var doc = new DesignerDocument();
        var node = new DesignerNode { Id = "n1", ModuleId = "builtin.database.linq", Name = "Query" };
        node.Properties["userCode"] = El("\"return db.orders.ToList();\"");
        node.Properties["connectionId"] = El("\"pg-main\"");
        node.Properties["tableNames"] = El("[\"orders\"]");
        doc.Nodes.Add(node);
        var sel = new SelectionState();
        sel.SelectNode("n1");
        var cut = this.Render(doc, sel, new CommandStack(doc));

        cut.Find("[data-testid=edit-in-linq-studio]").Click();

        var handoff = this.Services.GetRequiredService<Workflow.UI.Client.Linq.State.LinqStudioHandoff>();
        handoff.HasRequest.Should().BeTrue();
        handoff.NodeId.Should().Be("n1");
        handoff.Code.Should().Be("return db.orders.ToList();");
        handoff.ConnectionId.Should().Be("pg-main");
        handoff.TableNames.Should().ContainSingle().Which.Should().Be("orders");
        this.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .Uri.Should().EndWith("/linq-studio");
    }

    [Fact]
    public void LinqNode_HandoffResult_AppliedAsUndoableEdit()
    {
        var doc = new DesignerDocument();
        var node = new DesignerNode { Id = "n1", ModuleId = "builtin.database.linq", Name = "Query" };
        node.Properties["userCode"] = El("\"return db.\"");
        doc.Nodes.Add(node);
        var sel = new SelectionState();
        sel.SelectNode("n1");
        var cmd = new CommandStack(doc);
        var cut = this.Render(doc, sel, cmd);

        var handoff = this.Services.GetRequiredService<Workflow.UI.Client.Linq.State.LinqStudioHandoff>();
        handoff.Fulfill("n1", new Dictionary<string, JsonElement>
        {
            ["userCode"] = El("\"return db.orders.ToList();\""),
            ["connectionId"] = El("\"pg-main\""),
            ["compiledAssemblyKey"] = El("\"compiled-modules/abc.dll\""),
        });
        cut.Render(p => p.Add(x => x.Document, doc));

        doc.FindNode("n1")!.Properties["userCode"].GetString().Should().Be("return db.orders.ToList();");
        doc.FindNode("n1")!.Properties["compiledAssemblyKey"].GetString().Should().Be("compiled-modules/abc.dll");

        cmd.Undo();
        doc.FindNode("n1")!.Properties["userCode"].GetString().Should().Be("return db.");
        doc.FindNode("n1")!.Properties.Should().NotContainKey("compiledAssemblyKey");
    }
}
