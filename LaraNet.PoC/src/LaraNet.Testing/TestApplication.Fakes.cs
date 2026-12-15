namespace LaraNet.Testing;

// M19 phase 2a review (major 2): a fake made through a TestApplication is disposed with it, whoever owns the
// application. Laravel gets this from a fresh application per test; a shared application (a class fixture) would
// otherwise keep a bare Event.Fake(app) of one test for every later test.
public sealed partial class TestApplication
{
    private readonly List<IDisposable> _fakes = [];

    /// <summary>
    /// Remembers a fake so that <see cref="DisposeAsync"/> restores what it replaced. A fake is one slot per application,
    /// so a fake under which another <see cref="TestApplication"/>'s fake is still live is refused: two tests faking at
    /// once on a shared application would record each other's events (review finding V4).
    /// </summary>
    internal T Track<T>(T fake) where T : IDisposable, IOwnedFake
    {
        for (var below = fake.Previous; below is not null; below = below.Previous)
        {
            if (below.IsLive && below.Owner is { } owner && !ReferenceEquals(owner, this))
            {
                fake.Dispose();
                throw new InvalidOperationException(
                    $"{fake.Facade}.Fake: this application already has a live {below.Facade} fake from another TestApplication. "
                    + "A fake is one slot per application, so tests that fake on a shared application must not run in parallel "
                    + "(put them in one xUnit collection), or each test needs its own application. Dispose the other "
                    + "TestApplication, or its fake, first.");
            }
        }
        fake.Owner = this;
        lock (_fakes)
            _fakes.Add(fake);
        return fake;
    }

    // Newest first, so nested fakes unwind in order.
    private void DisposeFakes()
    {
        IDisposable[] fakes;
        lock (_fakes)
        {
            fakes = [.. _fakes];
            _fakes.Clear();
        }
        for (var i = fakes.Length - 1; i >= 0; i--)
            fakes[i].Dispose();
    }
}

/// <summary>What <see cref="TestApplication"/> needs to know about a fake it tracks.</summary>
internal interface IOwnedFake
{
    /// <summary>The <see cref="TestApplication"/> the fake was made from, or null when made from services.</summary>
    TestApplication? Owner { get; set; }

    /// <summary>False once disposed.</summary>
    bool IsLive { get; }

    /// <summary>The fake this one replaced on the application, if it is one of these fakes.</summary>
    IOwnedFake? Previous { get; }

    /// <summary>The facade's name, for messages: Event, Queue or Bus.</summary>
    string Facade { get; }
}
