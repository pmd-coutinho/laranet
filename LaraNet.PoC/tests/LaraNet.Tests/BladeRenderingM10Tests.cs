using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using LaraNet.Core.Views;
using LaraNet.Tests.ViewModels;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// M10: the templates under Views/ are compiled by the generator during this project's build. Each test renders one
/// and compares the output with a golden file under Golden/. Set LARANET_UPDATE_GOLDEN=1 to rewrite the golden files
/// after a deliberate change, then review the diff.
/// </summary>
public sealed class BladeRenderingM10Tests
{
    internal static PostListPage SamplePosts() => new(
        "Ada",
        [new Post("First <post>", "Ada", false), new Post("Second", "Bob & Co", true)],
        ["c#", "web"]);

    [Fact]
    public void LayoutSectionsParentComponentsLoopsAndStacks()
        => AssertGolden("posts-index.html", ViewRenderer.RenderToString(new Views_Posts_Index(SamplePosts())));

    [Fact]
    public void ForelseRendersTheEmptyBranchAndLastWorksWithoutACount()
    {
        var html = ViewRenderer.RenderToString(new Views_Posts_Index(new PostListPage("Ada", [], Enumerable.Empty<string>())));
        Assert.Contains("<p>No tags</p>", html);
        Assert.DoesNotContain("summary", html);
    }

    [Fact]
    public void TwoLevelLayoutWithParentHasSectionAndSectionMissing()
        => AssertGolden("nested-layout.html", ViewRenderer.RenderToString(new Views_Features_NestedLayout("left <side>")));

    [Fact]
    public void PushPrependStackAndSlots()
        => AssertGolden("stacks.html", ViewRenderer.RenderToString(new Views_Features_Stacks(null)));

    [Fact]
    public void HelpersControlFlowAndLoopVariable()
        => AssertGolden("helpers.html", ViewRenderer.RenderToString(new Views_Features_Helpers(new HelpersPage
        {
            Checked = true,
            Enabled = true,
            Selected = "b",
            Note = "n<",
            Grid = [[1, 2], [3]],
        })));

    [Fact]
    public void HelpersWithTheOtherBranches()
    {
        var html = ViewRenderer.RenderToString(new Views_Features_Helpers(new HelpersPage { Locked = true }));
        Assert.Contains("<input type=\"checkbox\"  disabled readonly required>", html);
        Assert.Contains("<option >b</option>", html);
        Assert.Contains("<div class=\"p-4 hidden\" style=\"color: red;\"></div>", html);
        Assert.Contains("<p>disabled</p>", html);
        Assert.DoesNotContain("<p>n&lt;</p>", html);
        Assert.Contains("<p>neither</p>", html);
    }

    [Fact]
    public void EscapingRawEchoJsonVerbatimAndLiteralAt()
        => AssertGolden("escaping.html", ViewRenderer.RenderToString(new Views_Features_Escaping(EscapingSample())));

    internal static EscapingPage EscapingSample() => new()
    {
        Text = "<b>\"Tom\" & 'Jerry'</b>",
        TrustedHtml = "<em>ok</em>",
        Number = -42,
        Price = 1.5m,
        Flag = true,
        Item = new EscapingItem("</script><script>alert(1)</script>"),
    };

    [Fact]
    public async Task RenderResponseWritesHtmlToTheResponsePipe()
    {
        var response = Views_Posts_Index.Render(SamplePosts(), statusCode: 201);
        Assert.Equal(201, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.ContentType);

        var pipe = new Pipe();
        var context = new DefaultHttpContext();
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>(new PipeBodyFeature(pipe.Writer));
        await response.WriteToAsync(context.Response, CancellationToken.None);
        await pipe.Writer.CompleteAsync();
        var read = await pipe.Reader.ReadAtLeastAsync(int.MaxValue / 2);
        var body = Encoding.UTF8.GetString(read.Buffer.ToArray());
        pipe.Reader.AdvanceTo(read.Buffer.End);

        Assert.Equal(201, context.Response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", context.Response.ContentType);
        Assert.Equal(ViewRenderer.RenderToString(new Views_Posts_Index(SamplePosts())), body);
    }

    [Fact]
    public void WritesToAnOutputThatReturnsSmallOrEmptySpansLikeKestrel()
    {
        // Kestrel's response PipeWriter returns an empty span from GetSpan() without a size hint before the response
        // starts (found by the M10 Native AOT proof over HTTP). This writer does that and never gives more than 16 bytes.
        var output = new StingyWriter();
        ViewRenderer.Render(new Views_Posts_Index(SamplePosts()), output);
        Assert.Equal(ViewRenderer.RenderToString(new Views_Posts_Index(SamplePosts())), Encoding.UTF8.GetString(output.Written.ToArray()));
        Assert.Equal(AssertGoldenText("escaping.html"), RenderStingy(new Views_Features_Escaping(EscapingSample())));
    }

    private static string RenderStingy(Template view)
    {
        var output = new StingyWriter();
        ViewRenderer.Render(view, output);
        return Encoding.UTF8.GetString(output.Written.ToArray());
    }

    private static string AssertGoldenText(string name, [CallerFilePath] string testFile = "")
        => File.ReadAllText(Path.Combine(Path.GetDirectoryName(testFile)!, "Golden", name));

    private sealed class StingyWriter : IBufferWriter<byte>
    {
        private byte[] _buffer = [];
        public List<byte> Written { get; } = [];

        public void Advance(int count) => Written.AddRange(_buffer.AsSpan(0, count).ToArray());

        public Memory<byte> GetMemory(int sizeHint = 0) => sizeHint == 0 ? Memory<byte>.Empty : Rent(sizeHint);

        public Span<byte> GetSpan(int sizeHint = 0) => sizeHint == 0 ? Span<byte>.Empty : Rent(sizeHint).Span;

        // As much as asked for, and no more than 16 bytes beyond a small request.
        private Memory<byte> Rent(int sizeHint) => _buffer = new byte[Math.Max(sizeHint, 16)];
    }

    [Fact]
    public void RuntimeExceptionsPointAtTheTemplateLine()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ViewRenderer.RenderToString(new Views_Features_Throws(new ThrowingPage())));
        Assert.Equal("boom from the model", error.Message);
        // The frame of the generated class carries the template's file and line ({{ Model.Explode() }} is on line 4).
        var frame = error.StackTrace!.Split('\n').Single(static l => l.Contains("Views_Features_Throws", StringComparison.Ordinal));
        Assert.Contains("Views/features/throws.blade.html:line 4", frame.Replace('\\', '/'), StringComparison.Ordinal);
    }

    [Fact]
    public void ViewsWithoutAModelRenderAndGetAParameterlessRender()
    {
        var response = Views_Features_Stacks.Render();
        Assert.Equal(200, response.StatusCode);
    }

    private static void AssertGolden(string name, string actual, [CallerFilePath] string testFile = "")
    {
        var path = Path.Combine(Path.GetDirectoryName(testFile)!, "Golden", name);
        if (Environment.GetEnvironmentVariable("LARANET_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual);
        }
        Assert.True(File.Exists(path), $"Missing golden file {path}. Run with LARANET_UPDATE_GOLDEN=1 to create it.");
        Assert.Equal(File.ReadAllText(path), actual);
    }

    private sealed class PipeBodyFeature(PipeWriter writer) : Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature
    {
        public Stream Stream => writer.AsStream();
        public PipeWriter Writer => writer;
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CompleteAsync() => Task.CompletedTask;
    }
}
