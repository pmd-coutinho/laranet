using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data.Factories;

/// <summary>
/// Something that makes or creates models of <typeparamref name="TModel"/>: a <see cref="Factory{TModel, TSelf}"/> (one
/// model) or its <see cref="FactoryBatch{TModel, TSelf}"/> (<c>Count(n)</c> models). Relations take one, so
/// <c>HasPosts(PostFactory.New().Count(3))</c> and <c>ForAuthor(AuthorFactory.New())</c> work the same way.
/// </summary>
public interface IFactory<TModel> where TModel : class
{
    /// <summary>Makes the models without saving them, inside <paramref name="run"/>. Used by relations.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    IReadOnlyList<TModel> MakeIn(FactoryRun run, Action<TModel>? attach);

    /// <summary>Creates and saves the models with <paramref name="db"/>, inside <paramref name="run"/>. Used by relations.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    Task<IReadOnlyList<TModel>> CreateIn(FactoryRun run, DbContext db, Action<TModel>? attach, CancellationToken ct);
}

/// <summary>
/// One <c>Make</c>, <c>Create</c> or <c>Raw</c> call and everything it makes for relations: the models given to
/// <c>Recycle</c>, which every <c>For</c> relation of their type reuses instead of making a new parent.
/// </summary>
public sealed class FactoryRun
{
    private readonly Dictionary<Type, List<object>> _recycled = [];
    private readonly Dictionary<Type, int> _recycleCursor = [];
    private readonly Dictionary<object, int> _sequences = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, object?> _shared = new(ReferenceEqualityComparer.Instance);

    /// <summary>The next index of the sequence <paramref name="key"/> in this run, from 0 (Laravel's <c>Sequence::$index</c>).</summary>
    internal int NextSequenceIndex(object key)
    {
        _sequences.TryGetValue(key, out var index);
        _sequences[key] = index + 1;
        return index;
    }

    /// <summary>The parent a <c>For</c> relation resolved earlier in this run, so every model shares it.</summary>
    internal bool TryGetShared(object relation, out object? parent) => _shared.TryGetValue(relation, out parent);

    internal void SetShared(object relation, object? parent) => _shared[relation] = parent;

    internal void Recycle(IEnumerable<object> models)
    {
        foreach (var model in models)
        {
            ArgumentNullException.ThrowIfNull(model);
            var type = model.GetType();
            if (!_recycled.TryGetValue(type, out var list))
                _recycled[type] = list = [];
            if (!list.Contains(model))
                list.Add(model);
        }
    }

    /// <summary>
    /// A recycled model of <typeparamref name="T"/>, or null. Laravel picks one at random; this takes them in turn, so a
    /// test that recycles three authors for six posts gets two posts per author, every run.
    /// </summary>
    internal T? Recycled<T>() where T : class
    {
        if (!_recycled.TryGetValue(typeof(T), out var list) || list.Count == 0)
            return null;
        _recycleCursor.TryGetValue(typeof(T), out var cursor);
        _recycleCursor[typeof(T)] = cursor + 1;
        return (T)list[cursor % list.Count];
    }
}

/// <summary>
/// Laravel's model factory (<c>Illuminate\Database\Eloquent\Factories\Factory</c>) for an EF Core entity. Write a
/// partial class that derives from it and fills a new model in <see cref="Definition"/>; the source generator adds
/// <c>New()</c>, the model's constructor call, <c>ToAttributes</c>, <c>CreateAsync(IServiceProvider)</c> with the
/// application's <c>DbContext</c>, and typed relation methods (<c>ForAuthor</c>, <c>HasPosts</c>) found from the
/// entity's navigations (diagnostics LN260–LN268).
/// </summary>
/// <remarks>
/// <para>A factory is immutable: <c>State</c>, <c>Sequence</c>, <c>For</c>, <c>Has</c>, <c>Recycle</c> and the
/// callbacks return a new factory, so a base factory kept in a field can be reused by several tests.</para>
/// <para>A model is built in Laravel's order: <see cref="Definition"/>, then the states and sequences in the order they
/// were added, then the attach step of a <c>Has</c> relation that is creating it, then the attributes passed to
/// <c>Make</c> or <c>Create</c>, then the <c>For</c> parents, then the <c>AfterMaking</c> callbacks. <c>Make</c>
/// attaches the parents right after the definition, so states can override them. <c>Create</c> resolves a parent only
/// after the states, and only when its navigation and foreign key are still unset, as Laravel resolves a
/// factory-valued <c>author_id</c> only when no state replaced it: a state that sets the parent creates no unused
/// parent row.</para>
/// <para><c>For</c> in <see cref="Configure"/> works like a definition attribute (<c>'author_id' =&gt;
/// Author::factory()</c>): one parent per model. <c>For</c> anywhere else works like Laravel's <c>for()</c>: one parent
/// shared by every model of the call, so <c>ForAuthor(AuthorFactory.New()).Count(3)</c> gives three posts by one
/// author.</para>
/// </remarks>
/// <example>
/// <code>
/// public sealed partial class PostFactory : Factory&lt;PostEntity, PostFactory&gt;
/// {
///     protected override void Definition(PostEntity post, FactoryContext f)
///     {
///         post.Slug = f.Fake.Slug();
///         post.Title = f.Fake.Sentence();
///     }
///
///     public PostFactory Published() => State(p => p.Status = "published");
/// }
///
/// var posts = await PostFactory.New().Published().ForAuthor().Count(3).CreateAsync(app.Services);
/// </code>
/// </example>
public abstract class Factory<TModel, TSelf> : IFactory<TModel>
    where TModel : class
    where TSelf : Factory<TModel, TSelf>
{
    private Action<TModel, FactoryContext>[] _states = [];
    private Relation[] _parents = [];
    private IChildren[] _children = [];
    private Action<TModel>[] _afterMaking = [];
    private Func<TModel, DbContext, CancellationToken, Task>[] _afterCreating = [];
    private object[] _recycle = [];
    private bool _configuring;

    /// <summary>Fills a new model with default values (Laravel's <c>definition()</c>).</summary>
    protected abstract void Definition(TModel model, FactoryContext f);

    /// <summary>
    /// A new, empty model. Generated when the model has an accessible parameterless constructor and no <c>required</c>
    /// members; override it otherwise (LN262).
    /// </summary>
    protected abstract TModel NewModel();

    /// <summary>
    /// Called once by the generated <c>New()</c> (Laravel's <c>configure()</c>): return a factory with the callbacks
    /// every model of this factory needs, for example <c>AfterCreating(...)</c>.
    /// </summary>
    protected virtual TSelf Configure() => (TSelf)this;

    /// <summary>
    /// Runs <see cref="Configure"/> for the generated <c>New()</c>. A <c>For</c> added inside it makes one parent per
    /// model (Laravel's definition attribute); any other <c>For</c> shares one parent per call (Laravel's <c>for()</c>).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected TSelf ConfigureNew()
    {
        _configuring = true;
        var configured = Configure();
        _configuring = false;
        configured._configuring = false;
        return configured;
    }

    /// <summary>
    /// The <c>DbContext</c> that saves this model, from a request-like scope of the application's services. Generated
    /// when exactly one <c>DbContext</c> in the model's assembly has a <c>DbSet</c> of it (LN264, LN267).
    /// </summary>
    protected virtual DbContext ResolveContext(IServiceProvider services)
        => throw new InvalidOperationException(
            $"{typeof(TSelf).Name} does not know which DbContext saves {typeof(TModel).Name} (the generator found none or several: LN264, LN267). Pass the DbContext: CreateAsync(db).");

    /// <summary>The model's scalar properties by name (Laravel's attributes array). Generated.</summary>
    public abstract IReadOnlyDictionary<string, object?> ToAttributes(TModel model);

    // ---------------------------------------------------------------- states

    /// <summary>Adds a state: a change applied after the definition (Laravel's <c>state()</c>).</summary>
    public TSelf State(Action<TModel> state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return With(f => f._states = [.. f._states, (model, _) => state(model)]);
    }

    /// <summary>Adds a state that reads the <see cref="FactoryContext"/> (its index in the batch, fake data).</summary>
    public TSelf State(Action<TModel, FactoryContext> state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return With(f => f._states = [.. f._states, state]);
    }

    /// <summary>
    /// Laravel's <c>sequence()</c>: the first model gets the first state, the second the second, and so on, starting
    /// again after the last. The sequence keeps counting across the whole <c>Make</c> or <c>Create</c> call, as
    /// Laravel's shared <c>Sequence</c> object does: in <c>HasPosts(PostFactory.New().Sequence(a, b).Count(3)).Count(2)</c>
    /// the six posts get <c>a, b, a, b, a, b</c>. A new call starts again at the first state; in Laravel, a factory object
    /// reused for a second <c>create()</c> continues where it stopped.
    /// </summary>
    public TSelf Sequence(params Action<TModel>[] states)
    {
        ArgumentNullException.ThrowIfNull(states);
        if (states.Length == 0)
            throw new ArgumentException("A sequence needs at least one state.", nameof(states));
        var copy = states.ToArray();
        var key = new object();
        return State((model, f) => copy[f.Run.NextSequenceIndex(key) % copy.Length](model));
    }

    /// <summary>
    /// Laravel's <c>sequence(fn (Sequence $sequence) => ...)</c>: a state that reads its <see cref="Sequence"/>.
    /// <see cref="Sequence.Index"/> counts across the whole call, and <see cref="Sequence.Count"/> is the number of states
    /// in the sequence (1 here), as in Laravel. The model's position in its batch is <see cref="FactoryContext.Index"/>,
    /// and the batch size <see cref="FactoryContext.Count"/>.
    /// </summary>
    public TSelf Sequence(Action<TModel, Sequence> state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var key = new object();
        return State((model, f) => state(model, new Sequence(f.Run.NextSequenceIndex(key), 1)));
    }

    /// <summary>A callback run on each model after it is made, before it is saved (Laravel's <c>afterMaking()</c>).</summary>
    public TSelf AfterMaking(Action<TModel> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return With(f => f._afterMaking = [.. f._afterMaking, callback]);
    }

    /// <summary>A callback run on each model after it is saved (Laravel's <c>afterCreating()</c>).</summary>
    public TSelf AfterCreating(Action<TModel> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return With(f => f._afterCreating = [.. f._afterCreating, (model, _, _) => { callback(model); return Task.CompletedTask; }]);
    }

    /// <summary>An async callback run on each model after it is saved, with the <c>DbContext</c> that saved it.</summary>
    public TSelf AfterCreating(Func<TModel, DbContext, CancellationToken, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return With(f => f._afterCreating = [.. f._afterCreating, callback]);
    }

    /// <summary>
    /// Laravel's <c>recycle()</c>: every <c>For</c> relation to a model of the same type, at any depth of this call,
    /// uses these models instead of making new ones.
    /// </summary>
    public TSelf Recycle(params object[] models)
    {
        ArgumentNullException.ThrowIfNull(models);
        return With(f => f._recycle = [.. f._recycle, .. models]);
    }

    /// <summary>Laravel's <c>recycle($collection)</c>.</summary>
    public TSelf Recycle<T>(IEnumerable<T> models) where T : class
    {
        ArgumentNullException.ThrowIfNull(models);
        return With(f => f._recycle = [.. f._recycle, .. models]);
    }

    // ---------------------------------------------------------------- relations

    /// <summary>
    /// Laravel's <c>for()</c>: the models belong to a parent that <paramref name="parent"/> makes (or creates, when the
    /// models are created), or to a recycled one. Outside <see cref="Configure"/>, every model of the call shares that
    /// one parent, as Laravel's <c>for()</c> resolves its factory once; inside <see cref="Configure"/>, each model gets
    /// its own, as a definition's <c>'user_id' =&gt; User::factory()</c> does. <paramref name="attach"/> sets the
    /// navigation and foreign key; the generated <c>For{Navigation}</c> methods pass it for you, with the navigation's
    /// name as <paramref name="relation"/>. A later <c>For</c> for the same <paramref name="relation"/> (the parent type's
    /// name by default) replaces the earlier one, as Laravel's <c>for()</c> overrides the definition's attribute.
    /// </summary>
    public TSelf For<TParent>(IFactory<TParent> parent, Action<TModel, TParent> attach, string? relation = null) where TParent : class
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(attach);
        return WithParent(new ParentFromFactory<TParent>(parent, attach, shared: !_configuring) { Key = relation ?? typeof(TParent).FullName! });
    }

    /// <summary>Laravel's <c>for($user)</c>: each model belongs to <paramref name="parent"/>, an existing model.</summary>
    public TSelf For<TParent>(TParent parent, Action<TModel, TParent> attach, string? relation = null) where TParent : class
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(attach);
        return WithParent(new ExistingParent<TParent>(parent, attach) { Key = relation ?? typeof(TParent).FullName! });
    }

    private TSelf WithParent(Relation relation)
        => With(f => f._parents = [.. f._parents.Where(p => p.Key != relation.Key), relation]);

    /// <summary>
    /// Laravel's <c>has()</c>: after each model is created, <paramref name="children"/> creates its children, each
    /// attached to it by <paramref name="attach"/>. <c>Make</c> does not make children, as in Laravel.
    /// </summary>
    public TSelf Has<TChild>(IFactory<TChild> children, Action<TChild, TModel> attach) where TChild : class
    {
        ArgumentNullException.ThrowIfNull(children);
        ArgumentNullException.ThrowIfNull(attach);
        return With(f => f._children = [.. f._children, new Children<TChild>(children, attach)]);
    }

    // ---------------------------------------------------------------- count

    /// <summary>Laravel's <c>count($n)</c>: makes or creates <paramref name="count"/> models.</summary>
    public FactoryBatch<TModel, TSelf> Count(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return new FactoryBatch<TModel, TSelf>((TSelf)this, count);
    }

    /// <summary>Laravel's <c>times($n)</c>, the same as <see cref="Count"/>.</summary>
    public FactoryBatch<TModel, TSelf> Times(int count) => Count(count);

    // ---------------------------------------------------------------- make, create, raw

    /// <summary>
    /// Makes a model without saving it (Laravel's <c>make()</c>). <c>For</c> parents are made in memory and not saved,
    /// unlike Laravel, whose <c>make()</c> creates belongs-to parents in the database (unless <c>withoutParents()</c>):
    /// LaraNet's <c>Make</c> never touches the database.
    /// </summary>
    public TModel Make(Action<TModel>? attributes = null) => MakeMany(NewRun(), 1, null, attributes)[0];

    /// <summary>The attributes a model would get, without saving anything (Laravel's <c>raw()</c>).</summary>
    public IReadOnlyDictionary<string, object?> Raw(Action<TModel>? attributes = null) => ToAttributes(Make(attributes));

    /// <summary>
    /// Creates a model and saves it with <paramref name="db"/> (Laravel's <c>create()</c>): the <c>For</c> parents
    /// first, then the model, then its <c>Has</c> children.
    /// </summary>
    public async Task<TModel> CreateAsync(DbContext db, Action<TModel>? attributes = null, CancellationToken ct = default)
        => (await CreateMany(NewRun(), db, 1, null, attributes, ct).ConfigureAwait(false))[0];

    /// <summary>
    /// Creates a model with the application's <c>DbContext</c>, resolved from a new scope of <paramref name="services"/>
    /// (for a test, <c>app.Services</c>).
    /// </summary>
    public async Task<TModel> CreateAsync(IServiceProvider services, Action<TModel>? attributes = null, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        return await CreateAsync(ResolveContext(scope.ServiceProvider), attributes, ct).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<TModel>> CreateManyInScope(IServiceProvider services, int count, Action<TModel>? attributes, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        return await CreateMany(NewRun(), ResolveContext(scope.ServiceProvider), count, null, attributes, ct).ConfigureAwait(false);
    }

    IReadOnlyList<TModel> IFactory<TModel>.MakeIn(FactoryRun run, Action<TModel>? attach) => MakeMany(run, 1, attach, null);

    Task<IReadOnlyList<TModel>> IFactory<TModel>.CreateIn(FactoryRun run, DbContext db, Action<TModel>? attach, CancellationToken ct)
        => CreateMany(run, db, 1, attach, null, ct);

    internal FactoryRun NewRun() => new();

    internal IReadOnlyList<TModel> MakeMany(FactoryRun run, int count, Action<TModel>? attach, Action<TModel>? attributes)
    {
        run.Recycle(_recycle);
        var models = new TModel[count];
        for (var i = 0; i < count; i++)
        {
            var model = NewModel() ?? throw new InvalidOperationException($"{typeof(TSelf).Name}.NewModel() returned null.");
            var context = new FactoryContext(i, count, run);
            Definition(model, context);
            // Make attaches the parents before the states, so a state can still replace them.
            foreach (var parent in _parents)
                parent.Attach(model, parent.Make(run));
            Finish(model, context, attach, attributes);
            foreach (var callback in _afterMaking)
                callback(model);
            models[i] = model;
        }
        return models;
    }

    internal async Task<IReadOnlyList<TModel>> CreateMany(
        FactoryRun run, DbContext db, int count, Action<TModel>? attach, Action<TModel>? attributes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        run.Recycle(_recycle);

        var models = new TModel[count];
        for (var i = 0; i < count; i++)
        {
            var model = NewModel() ?? throw new InvalidOperationException($"{typeof(TSelf).Name}.NewModel() returned null.");
            var context = new FactoryContext(i, count, run);
            Definition(model, context);
            var before = Array.ConvertAll(_parents, parent => parent.Snapshot(db, model));
            Finish(model, context, attach, attributes);
            // The parents last, as Laravel expands factory-valued attributes after the states: a parent is created only
            // when no state, Has attach step or attribute changed its navigation or foreign key. (The definition may
            // set them: For overrides the definition, as Laravel's for() does.)
            for (var p = 0; p < _parents.Length; p++)
            {
                var parent = _parents[p];
                if (!parent.ChangedSince(before[p], db, model))
                    parent.Attach(model, await parent.CreateAsync(run, db, ct).ConfigureAwait(false));
            }
            foreach (var callback in _afterMaking)
                callback(model);
            models[i] = model;
        }

        db.AddRange(models);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        foreach (var model in models)
        {
            foreach (var children in _children)
                await children.CreateFor(run, db, model, ct).ConfigureAwait(false);
            foreach (var callback in _afterCreating)
                await callback(model, db, ct).ConfigureAwait(false);
        }
        return models;
    }

    private void Finish(TModel model, FactoryContext context, Action<TModel>? attach, Action<TModel>? attributes)
    {
        foreach (var state in _states)
            state(model, context);
        attach?.Invoke(model);
        attributes?.Invoke(model);
    }

    private TSelf With(Action<Factory<TModel, TSelf>> change)
    {
        var copy = (Factory<TModel, TSelf>)MemberwiseClone();
        change(copy);
        return (TSelf)copy;
    }

    // ---------------------------------------------------------------- relation plumbing

    private abstract class Relation
    {
        /// <summary>The relation's name: a later For with the same one replaces this. The generated methods use the navigation's name.</summary>
        public required string Key { get; init; }

        public abstract object? Make(FactoryRun run);
        public abstract Task<object?> CreateAsync(FactoryRun run, DbContext db, CancellationToken ct);
        public abstract void Attach(TModel model, object? parent);

        /// <summary>
        /// The navigation named <see cref="Key"/> and its foreign key values, or null when <see cref="Key"/> is not a
        /// reference navigation on the model's EF Core type (then the relation always attaches).
        /// </summary>
        public object?[]? Snapshot(DbContext db, TModel model)
        {
            if (db.Model.FindEntityType(typeof(TModel)) is not { } entityType ||
                entityType.FindNavigation(Key) is not { IsCollection: false, IsOnDependent: true } navigation)
                return null;
            var entry = db.Entry(model);
            var values = new object?[navigation.ForeignKey.Properties.Count + 1];
            values[0] = entry.Reference(navigation.Name).CurrentValue;
            for (var i = 0; i < navigation.ForeignKey.Properties.Count; i++)
                values[i + 1] = entry.Property(navigation.ForeignKey.Properties[i].Name).CurrentValue;
            return values;
        }

        /// <summary>True when something after the definition set the navigation or a foreign key value.</summary>
        public bool ChangedSince(object?[]? before, DbContext db, TModel model)
        {
            if (before is null || Snapshot(db, model) is not { } now)
                return false;
            if (!ReferenceEquals(before[0], now[0]))
                return true;
            for (var i = 1; i < now.Length; i++)
            {
                if (!Equals(before[i], now[i]))
                    return true;
            }
            return false;
        }
    }

    private sealed class ParentFromFactory<TParent>(IFactory<TParent> factory, Action<TModel, TParent> attach, bool shared) : Relation
        where TParent : class
    {
        public override object? Make(FactoryRun run)
        {
            if (shared && run.TryGetShared(this, out var made))
                return made;
            var parent = run.Recycled<TParent>() ?? factory.MakeIn(run, null)[0];
            if (shared)
                run.SetShared(this, parent);
            return parent;
        }

        public override async Task<object?> CreateAsync(FactoryRun run, DbContext db, CancellationToken ct)
        {
            if (shared && run.TryGetShared(this, out var created))
                return created;
            var parent = run.Recycled<TParent>() ?? (await factory.CreateIn(run, db, null, ct).ConfigureAwait(false))[0];
            if (shared)
                run.SetShared(this, parent);
            return parent;
        }

        public override void Attach(TModel model, object? parent) => attach(model, (TParent)parent!);
    }

    private sealed class ExistingParent<TParent>(TParent parent, Action<TModel, TParent> attach) : Relation
        where TParent : class
    {
        public override object? Make(FactoryRun run) => parent;

        public override Task<object?> CreateAsync(FactoryRun run, DbContext db, CancellationToken ct) => Task.FromResult<object?>(parent);

        public override void Attach(TModel model, object? value) => attach(model, (TParent)value!);
    }

    private interface IChildren
    {
        Task CreateFor(FactoryRun run, DbContext db, TModel parent, CancellationToken ct);
    }

    private sealed class Children<TChild>(IFactory<TChild> factory, Action<TChild, TModel> attach) : IChildren
        where TChild : class
    {
        public Task CreateFor(FactoryRun run, DbContext db, TModel parent, CancellationToken ct)
            => factory.CreateIn(run, db, child => attach(child, parent), ct);
    }
}

/// <summary><c>Count(n)</c> of a factory: <see cref="Make"/> and <see cref="CreateAsync(DbContext, Action{TModel}?, CancellationToken)"/> return lists.</summary>
public sealed class FactoryBatch<TModel, TSelf> : IFactory<TModel>
    where TModel : class
    where TSelf : Factory<TModel, TSelf>
{
    internal FactoryBatch(TSelf factory, int count)
    {
        Factory = factory;
        Size = count;
    }

    /// <summary>The factory that makes each model.</summary>
    public TSelf Factory { get; }

    /// <summary>How many models a call makes.</summary>
    public int Size { get; }

    /// <summary>Makes the models without saving them.</summary>
    public IReadOnlyList<TModel> Make(Action<TModel>? attributes = null) => Factory.MakeMany(Factory.NewRun(), Size, null, attributes);

    /// <summary>The attributes of each model, without saving anything.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> Raw(Action<TModel>? attributes = null)
        => Make(attributes).Select(Factory.ToAttributes).ToArray();

    /// <summary>Creates the models and saves them with <paramref name="db"/>.</summary>
    public Task<IReadOnlyList<TModel>> CreateAsync(DbContext db, Action<TModel>? attributes = null, CancellationToken ct = default)
        => Factory.CreateMany(Factory.NewRun(), db, Size, null, attributes, ct);

    /// <summary>Creates the models with the application's <c>DbContext</c>, from a new scope of <paramref name="services"/>.</summary>
    public Task<IReadOnlyList<TModel>> CreateAsync(IServiceProvider services, Action<TModel>? attributes = null, CancellationToken ct = default)
        => Factory.CreateManyInScope(services, Size, attributes, ct);

    IReadOnlyList<TModel> IFactory<TModel>.MakeIn(FactoryRun run, Action<TModel>? attach) => Factory.MakeMany(run, Size, attach, null);

    Task<IReadOnlyList<TModel>> IFactory<TModel>.CreateIn(FactoryRun run, DbContext db, Action<TModel>? attach, CancellationToken ct)
        => Factory.CreateMany(run, db, Size, attach, null, ct);
}

/// <summary>
/// Where a sequence is (Laravel's <c>Sequence</c>): <see cref="Index"/> counts the models the sequence has served in this
/// call, from 0, and <see cref="Count"/> is the number of states in the sequence.
/// </summary>
public readonly record struct Sequence(int Index, int Count);
