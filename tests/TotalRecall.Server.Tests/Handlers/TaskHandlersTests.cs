using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Server.Handlers;
using Xunit;

namespace TotalRecall.Server.Tests.Handlers;

public sealed class TaskHandlersTests
{
    private readonly TaskList _list = new();

    private Task<ToolCallResult> Create(object arguments) => Call(new TaskCreateHandler(_list), arguments);
    private Task<ToolCallResult> Update(object arguments) => Call(new TaskUpdateHandler(_list), arguments);
    private Task<ToolCallResult> List() => Call(new TaskListHandler(_list), new { });

    private static Task<ToolCallResult> Call(IToolHandler handler, object arguments) =>
        handler.ExecuteAsync(JsonSerializer.SerializeToElement(arguments), CancellationToken.None);

    private static string[] Rows(ToolCallResult result)
    {
        using var document = JsonDocument.Parse(result.Content[0].Text);
        return document.RootElement.GetProperty("tasks").EnumerateArray()
            .Select(t => $"{t.GetProperty("id").GetString()} {t.GetProperty("status").GetString()} {t.GetProperty("subject").GetString()}")
            .ToArray();
    }

    private static string[] Subjects(int count, string subject = "s") => Enumerable.Repeat(subject, count).ToArray();

    [Fact]
    public async Task Create_AnswersTheWholeList_EachNewTaskPending()
    {
        await Create(new { subjects = new[] { "one" } });

        var result = await Create(new { subjects = new[] { "two", "three" } });

        Assert.Equal(new[] { "1 pending one", "2 pending two", "3 pending three" }, Rows(result));
    }

    [Fact]
    public async Task Update_ChangesStatusAndSubject_AndAnswersTheWholeList()
    {
        await Create(new { subjects = new[] { "one", "two" } });

        await Update(new { id = "2", status = "in_progress" });
        var result = await Update(new { id = "1", subject = "uno" });

        Assert.Equal(new[] { "1 pending uno", "2 in_progress two" }, Rows(result));
    }

    [Fact]
    public async Task List_OfNothing_IsEmpty() => Assert.Empty(Rows(await List()));

    [Fact]
    public async Task Subject_HasWhitespaceCollapsed_AndControlAndFormatCharactersRemoved()
    {
        var result = await Create(new { subjects = new[] { "  a\n\tb\u0007​  c " } });

        Assert.Equal(new[] { "1 pending a b c" }, Rows(result));
    }

    [Fact]
    public async Task Update_TreatsNullAsAbsent()
    {
        await Create(new { subjects = new[] { "one" } });

        var result = await Update(new { id = "1", status = "completed", subject = (string?)null });

        Assert.Equal(new[] { "1 completed one" }, Rows(result));
    }

    [Fact]
    public async Task Subject_KeepsTheJoinersThatSpellingAndEmojiNeed()
    {
        const string subject = "\u0645\u06cc\u200c\u0631\u0648\u0645 \U0001F469\u200D\U0001F4BB";

        var result = await Create(new { subjects = new[] { subject } });

        Assert.Equal(new[] { "1 pending " + subject }, Rows(result));
        await Assert.ThrowsAsync<ArgumentException>(() => Create(new { subjects = new[] { "\u200c \u200d" } }));
    }

    [Fact]
    public async Task Subject_HasNoJoinerOrSpaceAtEitherEnd()
    {
        var result = await Create(new { subjects = new[] { "\u200d  fix it \u200c" } });

        Assert.Equal(new[] { "1 pending fix it" }, Rows(result));
    }

    public static IEnumerable<object[]> RefusedCreates() => new[]
    {
        new object[] { new { } },
        new object[] { new { subjects = Array.Empty<string>() } },
        new object[] { new { subjects = Subjects(21) } },
        new object[] { new { subjects = new[] { "fine", "  ​ " } } },
        new object[] { new { subjects = new[] { new string('x', 201) } } },
        new object[] { new { subjects = new object[] { 7 } } },
    };

    [Theory]
    [MemberData(nameof(RefusedCreates))]
    public async Task Create_Refused_ChangesNothing(object arguments)
    {
        await Create(new { subjects = new[] { "one" } });
        await Update(new { id = "1", status = "completed" });

        await Assert.ThrowsAsync<ArgumentException>(() => Create(arguments));

        // The finished list is still there: a refused create does not start a new one.
        Assert.Equal(new[] { "1 completed one" }, Rows(await List()));
    }

    public static IEnumerable<object[]> RefusedUpdates() => new[]
    {
        new object[] { new { id = "9", status = "completed" } },
        new object[] { new { status = "completed" } },
        new object[] { new { id = "1" } },
        new object[] { new { id = "1", status = "done" } },
        new object[] { new { id = "1", subject = " " } },
        new object[] { new { id = "1", status = "completed", subject = new string('x', 201) } },
        new object[] { new { id = "1", status = 5, subject = "renamed" } },
        new object[] { new { id = "1", status = "completed", subject = new[] { "x" } } },
        new object[] { new { id = 1, status = "completed" } },
    };

    [Theory]
    [MemberData(nameof(RefusedUpdates))]
    public async Task Update_Refused_ChangesNothing(object arguments)
    {
        await Create(new { subjects = new[] { "one" } });

        await Assert.ThrowsAsync<ArgumentException>(() => Update(arguments));

        Assert.Equal(new[] { "1 pending one" }, Rows(await List()));
    }

    [Fact]
    public async Task Create_PastFiftyTasks_IsRefused()
    {
        await Create(new { subjects = Subjects(20) });
        await Create(new { subjects = Subjects(20) });
        await Create(new { subjects = Subjects(10) });

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Create(new { subjects = new[] { "one more" } }));

        Assert.Contains("50", refused.Message);
        Assert.Equal(50, Rows(await List()).Length);
    }

    [Fact]
    public async Task Create_PastFiftyWithCompletedTasks_DropsTheOldestCompletedOnes()
    {
        await Create(new { subjects = Subjects(20) });
        await Create(new { subjects = Subjects(20) });
        await Create(new { subjects = Subjects(10) });
        foreach (var id in new[] { "2", "4", "6" })
            await Update(new { id, status = "completed" });

        var ids = Rows(await Create(new { subjects = Subjects(2) })).Select(row => row.Split(' ')[0]).ToArray();

        // Room for two: the two oldest finished tasks go, the third stays.
        Assert.Equal(50, ids.Length);
        Assert.DoesNotContain("2", ids);
        Assert.DoesNotContain("4", ids);
        Assert.Contains("6", ids);
        Assert.Contains("52", ids);
    }

    [Fact]
    public async Task Create_PastFiftyUnfinishedTasks_IsRefused_AndDropsNothing()
    {
        await Create(new { subjects = Subjects(20) });
        await Create(new { subjects = Subjects(20) });
        await Create(new { subjects = Subjects(10) });
        await Update(new { id = "1", status = "completed" });

        await Assert.ThrowsAsync<ArgumentException>(() => Create(new { subjects = Subjects(2) }));

        var rows = Rows(await List());
        Assert.Equal(50, rows.Length);
        Assert.Equal("1 completed s", rows[0]);
    }

    [Fact]
    public async Task Create_AfterEveryTaskIsCompleted_StartsANewList_WithFreshIds()
    {
        await Create(new { subjects = new[] { "one", "two" } });
        await Update(new { id = "1", status = "completed" });
        await Update(new { id = "2", status = "completed" });

        var result = await Create(new { subjects = new[] { "three" } });

        Assert.Equal(new[] { "3 pending three" }, Rows(result));
    }

    [Fact]
    public async Task LargestAnswer_StaysUnder65000Characters()
    {
        // 200 UTF-16 code units of supplementary characters, which the encoder escapes.
        var subject = string.Concat(Enumerable.Repeat("\U0001F600", 100));
        await Create(new { subjects = Subjects(20, subject) });
        await Create(new { subjects = Subjects(20, subject) });
        var result = await Create(new { subjects = Subjects(10, subject) });

        Assert.Equal(50, Rows(result).Length);
        Assert.InRange(result.Content[0].Text.Length, 1, 64_999);
    }

    [Fact]
    public async Task OrdinaryNonAsciiText_IsNotEscaped()
    {
        var result = await Create(new { subjects = new[] { "überprüfen 日本" } });

        Assert.Contains("überprüfen 日本", result.Content[0].Text);
    }

    [Fact]
    public async Task ParallelCreates_LoseNothing()
    {
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() => Create(new { subjects = new[] { $"t{i}" } }))));

        var ids = Rows(await List()).Select(row => row.Split(' ')[0]).ToArray();

        Assert.Equal(50, ids.Distinct().Count());
    }
}
