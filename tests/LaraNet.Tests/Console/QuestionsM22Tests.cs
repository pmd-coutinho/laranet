using LaraNet.Core.Cli;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: the questions the Laravel recording does not cover (secret, anticipate, several choices).</summary>
public sealed class QuestionsM22Tests
{
    private static (ConsoleQuestions Questions, ConsoleOutput Output) Make(string answers, bool interactive = true)
    {
        var output = ConsoleOutput.Buffered();
        return (new ConsoleQuestions(output, new StringReader(answers), interactive), output);
    }

    [Fact]
    public void Secret_reads_a_line_without_echoing_it_and_is_null_when_not_interactive()
    {
        var (questions, output) = Make("hunter2\n");
        Assert.Equal("hunter2", questions.Secret("Password?"));
        var text = output.Fetch();
        Assert.Contains("Password?", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);

        (questions, _) = Make("\n");
        Assert.Null(questions.Secret("Password?"));
        (questions, _) = Make("hunter2\n", interactive: false);
        Assert.Null(questions.Secret("Password?"));
    }

    [Fact]
    public void Anticipate_reads_an_answer_or_gives_the_default()
    {
        var (questions, output) = Make("Tay\n\n");
        Assert.Equal("Tay", questions.Anticipate("Name?", ["Taylor", "Abigail"]));
        Assert.Equal("Taylor", questions.Anticipate("Name?", ["Taylor", "Abigail"], "Taylor"));
        Assert.Contains("Name? [Taylor]", output.Fetch(), StringComparison.Ordinal);
        (questions, _) = Make("", interactive: false);
        Assert.Equal("Abigail", questions.Anticipate("Name?", ["Taylor"], "Abigail"));
    }

    [Fact]
    public void Choices_accepts_several_indexes_or_values()
    {
        var (questions, _) = Make("0, blue\n");
        Assert.Equal(["red", "blue"], questions.Choices("Colours?", ["red", "green", "blue"]));
        (questions, _) = Make("\n");
        Assert.Equal(["green"], questions.Choices("Colours?", ["red", "green", "blue"], 1));
    }
}
