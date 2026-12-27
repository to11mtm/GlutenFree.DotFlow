// <copyright file="TemplateTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Processes.Templates;

/// <summary>What a page is made of, what is refused, and that no template can harm the server.</summary>
public sealed class TemplateTests
{
    [Fact]
    public void Blocks_KeepTheirKindAndOrder()
    {
        var page = Render(
            """
            input n number
            input l list
            section {{n}} things
              figures
                a = {{n}}
              facts
                b = {{n}}
              table l first 1
                C = {{item}}
              bar n of 4 Share
              note Look
              link Open to https://example.com
            """,
            new { n = 2, l = new[] { "x", "y" } });

        page.Problems.Should().BeEmpty();
        var section = page.Blocks.Should().ContainSingle().Which.Should().BeOfType<SectionBlock>().Subject;
        section.Title.Should().Be("2 things");
        section.Blocks.Select(b => b.GetType().Name).Should().Equal("FiguresBlock", "FactsBlock", "TableBlock", "BarBlock", "NoteBlock", "LinkBlock");
        section.Blocks[2].Should().BeEquivalentTo(new TableBlock(["C"], [["x"]], 1));
        section.Blocks[3].Should().Be(new BarBlock("Share", 0.5m, "50%"));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://example.com")]
    [InlineData("https://")]
    [InlineData("https://a.example/\" onclick=\"x")]
    [InlineData("https://a.example/\u0000")]
    [InlineData(" https://a.example")]
    public void ALink_ThatIsntPlainHttps_IsShownAsText(string address)
    {
        var page = Render("input u text\nlink The offer to {{u}}", new { u = address });

        page.Blocks.Should().Equal(new TextBlock("The offer"));
        page.Problems.Should().ContainSingle().Which.Text.Should().Be("a link has to start with https://");
    }

    [Theory]
    [InlineData("(")]
    [InlineData("not ")]
    public void ADeeplyNestedCondition_IsRefused(string opening)
        => Template.Read($"input a text\nwhen {string.Concat(Enumerable.Repeat(opening, 4_900))}a\n  text x")
            .Problems.Should().ContainSingle().Which.Text.Should().Contain("nested too deeply");

    [Fact]
    public void ALongCondition_IsFine()
        => Render($"input a text\nwhen {string.Join(" and ", Enumerable.Repeat("a", 3_000))}\n  text x", new { a = "1" }).Blocks.Should().Equal(new TextBlock("x"));

    [Fact]
    public void DeeplyNestedLines_AreRefused()
    {
        var lines = string.Concat(Enumerable.Range(0, 150).Select(i => new string(' ', i) + "when a\n"));
        Template.Read("input a text\n" + lines + new string(' ', 150) + "text x").Problems.Should().ContainSingle().Which.Text.Should().Contain("nested too deeply");
    }

    [Fact]
    public void APartThatUsesItself_Ends()
    {
        var parts = new Dictionary<string, Template> { ["a"] = Template.Read("text x\nuse a") };

        var page = Template.Read("use a").Render(default, parts);

        page.Blocks.Should().HaveCount(5);
        page.Problems.Should().ContainSingle().Which.Text.Should().Contain("5 deep");
    }

    [Fact]
    public void ListsInLists_EndSoon()
    {
        var time = Stopwatch.StartNew();
        var page = Render("input l list\neach l\n  each l\n    each l\n      text x", new { l = Enumerable.Range(0, 200) });

        page.Problems.Should().ContainSingle().Which.Text.Should().Contain("2000 blocks");
        time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void APageThatGetsTooLong_Stops()
    {
        var columns = string.Concat(Enumerable.Repeat("    A = {{item}}\n", 500));
        var page = Render("input l list\neach l\n  table l\n" + columns, new { l = Enumerable.Repeat(new string('x', 1_000), 200) });

        PlainText.Write(page).Length.Should().BeLessThan(1_500_000);
        page.Problems.Should().ContainSingle().Which.Text.Should().Contain("too long");
    }

    [Fact]
    public void ATemplateThatIsTooLong_IsntRead() => Template.Read(new string('#', 20_001)).Problems.Should().ContainSingle().Which.Text.Should().Contain("20000");

    [Theory]
    [InlineData("{{a | plus 1}}", "1e400")]
    [InlineData("{{a | times 10}}", "79228162514264337593543950335")]
    [InlineData("{{a | percent}}", "79228162514264337593543950335")]
    public void ANumberThatIsTooLarge_IsReported(string text, string number)
    {
        var page = Template.Read("input a number\ntext " + text).Render(JsonElement.Parse($"{{\"a\":{number}}}"));

        page.Blocks.Should().Equal(new TextBlock("(missing)"));
        page.Problems.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    public void ValuesThatArentAnObject_CountAsNone(string json)
        => Template.Read("input a text\ntext {{a}}").Render(JsonElement.Parse(json)).Blocks.Should().Equal(new TextBlock("(missing)"));

    [Fact]
    public void TheServersLanguage_ChangesNothing()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Render("input a number\ntext {{a | money}} {{a}} {{a | percent}}\nwhen a > 1234.4\n  text more", new { a = 1234.5m })
                .Blocks.Should().Equal(new TextBlock("€1,234.50 1234.5 123,450%"), new TextBlock("more"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void WindowsLineEndings_AreFine() => Render("input a text\r\nfacts\r\n  A = {{a}}\r\n", new { a = "x" }).Problems.Should().BeEmpty();

    [Fact]
    public void Check_FindsMistakesWithoutValues()
    {
        var parts = new Dictionary<string, Template> { ["p"] = Template.Read("input y text\ntext {{y}}") };

        Template.Read("input a text\ntext {{b}}\nwhen c > 1 or has d\n  use p x=a\n  use q").Check(parts).Should().Equal(
            new TemplateProblem(2, "“b” isn’t an input. Add “input b text” or correct the name"),
            new TemplateProblem(3, "“c” isn’t an input. Add “input c text” or correct the name"),
            new TemplateProblem(3, "“d” isn’t an input. Add “input d text” or correct the name"),
            new TemplateProblem(4, "the part “p” has no input “x”"),
            new TemplateProblem(4, "the part “p” also needs “y=…”"),
            new TemplateProblem(5, "there is no part “q”"));
    }

    [Fact]
    public void Check_TrustsNamesInsideAList()
        => Template.Read("input l list\ntable l\n  N = {{name}}\neach l\n  text {{name}}").Check().Should().BeEmpty();

    [Fact]
    public void ALineThatCantBeRead_IsNamed_AndTheRestIsShown()
    {
        var page = Render("text {{a\ntext ok\nfigures\n  no equals\nwhen\notherwise\n  text x", new { });

        page.Blocks.Should().Equal(new TextBlock("ok"));
        page.Problems.Select(p => p.Line).Should().Equal(1, 4, 5, 6);
    }

    private static RenderedPage Render(string template, object data) => Template.Read(template).Render(JsonSerializer.SerializeToElement(data));
}
