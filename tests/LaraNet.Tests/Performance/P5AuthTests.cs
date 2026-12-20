using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// P5 (M17 auth, round 2): the guards' per-request allocation, Sanctum's secret check, and the vectorised Argon2
/// compression function. The allocation tests follow P1's rules (<see cref="P1AllocationRegressionTests"/>): Release
/// only, alone in the <see cref="P1AllocationCollection"/>, the minimum of warmed-up rounds, bounds between the new
/// figure and the old. The Argon2 tests hold every kernel to the scalar one, the reference port.
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed class P5AuthTests(ITestOutputHelper output)
{
    private const string AppKey = "base64:BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc=";

    private static long MeasurePerOp(int iterations, Action action)
    {
        // M25: whatever another test read from Context must not change what a request allocates here.
        using var isolated = LaraNet.Core.Logging.Context.IsolateForTests();
        var hooks = TestingHooks.Active;
        TestingHooks.Active = false;
        try
        {
            // Warm well past tiering (CI's runtime patch differs from the local one: measure hot code only).
            for (var i = 0; i < 2_000; i++)
                action();
            var best = long.MaxValue;
            for (var round = 0; round < 5; round++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < iterations; i++)
                    action();
                best = Math.Min(best, (GC.GetAllocatedBytesForCurrentThread() - before) / iterations);
            }
            return best;
        }
        finally
        {
            TestingHooks.Active = hooks;
        }
    }

    // ------------------------------------------------------------------------------------------- guard allocations

    /// <summary>The routes of the guard benchmark, as a controller (scoped, as generated dispatchers resolve it).</summary>
    public sealed class GuardController(AuthorTokenAuthenticator authenticator)
    {
        public ValueTask<Response> None(Request request) => ValueTask.FromResult(Response.Text("Ada"));

        public ValueTask<Response> Hand(Request request)
        {
            var result = authenticator.Authenticate(request.Header("Authorization"));
            if (!result.IsAuthenticated)
                return ValueTask.FromResult(request.Unauthenticated());
            request.SetUser(result.Author!);
            return ValueTask.FromResult(Response.Text(result.Author!.Name));
        }

        public ValueTask<Response> Show(Request request)
            => ValueTask.FromResult(Response.Text(request.GetUser<P1AllocationRegressionTests.P1AuthUser>()!.Name));
    }

    [ReleaseOnlyFact]
    public async Task Token_and_Sanctum_guards_allocate_within_512_B_of_the_hand_written_check()
    {
        const string apiToken = "ada-api-token-0123456789";
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var users = new InMemoryUserProvider<P1AllocationRegressionTests.P1AuthUser>(hasher,
        [
            new P1AllocationRegressionTests.P1AuthUser
            {
                Id = 1, Name = "Ada", Email = "ada@example.com",
                ApiToken = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(apiToken))),
            },
        ], static u => u.Copy(), static (u, k) => k switch { "email" => u.Email, "api_token" => u.ApiToken, _ => null });
        var authenticator = new AuthorTokenAuthenticator("p5-signing-key");
        using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddAppKey(AppKey);
                s.AddSingleton(authenticator);
                s.AddScoped<GuardController>();
                s.AddAuth(o =>
                {
                    o.Provider("users", users).TokenGuard("api", hash: true).SanctumGuard();
                    o.DefaultGuard = "api";
                    o.Sanctum.Guards.Clear();
                });
                s.AddSanctum();
            })
            .WithRoutes(r => r.Map(router =>
            {
                // The guard benchmark's routes (GuardBenchmarks): controllers, as the publishing app serves its routes.
                router.Get("/api/hand", static (sp, req) => sp.GetRequiredService<GuardController>().Hand(req));
                router.Get("/api/token", static (sp, req) => sp.GetRequiredService<GuardController>().Show(req), Requires.Auth("api"));
                router.Get("/api/sanctum", static (sp, req) => sp.GetRequiredService<GuardController>().Show(req), Requires.Auth("sanctum"));
                // P4's routes: closures over singletons, so the request scope holds nothing but what the guard resolves.
                router.Get("/closure/hand", static (sp, req) => sp.GetRequiredService<AuthorTokenAuthenticator>().Authenticate(req.Header("Authorization")) is { IsAuthenticated: true } result
                    ? ValueTask.FromResult(Response.Text(result.Author!.Name))
                    : ValueTask.FromResult(req.Unauthenticated()));
                router.Get("/closure/token", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AllocationRegressionTests.P1AuthUser>()!.Name)), Requires.Auth("api"));
                router.Get("/closure/sanctum", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AllocationRegressionTests.P1AuthUser>()!.Name)), Requires.Auth("sanctum"));
            }))
            .Build();
        var created = await app.Services.GetRequiredService<PersonalAccessTokens>().CreateTokenAsync("users", "1", "bench");
        var handHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + authenticator.CreateToken(1) };
        var tokenHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + apiToken };
        var sanctumHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + created.PlainTextToken };

        long Measure(string path, Dictionary<string, string> headers) => MeasurePerOp(256, () =>
        {
            var response = app.Kernel.HandleAsync(Request.Create("GET", path, headers: headers), CancellationToken.None).GetAwaiter().GetResult();
            if (response.StatusCode != 200)
                throw new InvalidOperationException($"{path}: {response.StatusCode}");
        });

        var hand = Measure("/api/hand", handHeaders);
        var token = Measure("/api/token", tokenHeaders) - hand;
        var sanctum = Measure("/api/sanctum", sanctumHeaders) - hand;
        var closureHand = Measure("/closure/hand", handHeaders);
        var closureToken = Measure("/closure/token", tokenHeaders) - closureHand;
        var closureSanctum = Measure("/closure/sanctum", sanctumHeaders) - closureHand;
        output.WriteLine($"controller routes: hand={hand} B, token +{token} B, Sanctum +{sanctum} B; closure routes: hand={closureHand} B, token +{closureToken} B, Sanctum +{closureSanctum} B");

        // Over the hand-written check, as GuardBenchmarks measures it: before P5's code changes +440 B and +456 B on
        // these routes (the macOS round's +624 B and +640 B were closure routes: the request scope's table, 184 B,
        // was the guard's alone there); after, +416 B (AuthManager 104 -> 80 B) and +376 B (also no abilities copy).
        Assert.True(token <= 428, $"The token guard allocated {token} B over the hand-written check (bound 428 B).");
        Assert.True(sanctum <= 416, $"The Sanctum guard allocated {sanctum} B over the hand-written check (bound 416 B).");
        // Closure routes (the macOS round's benchmark shape), over the hand-written check on a closure route too:
        // previously +600 B and +560 B because GuardCurrentPasswordVerifier resolved a scoped service on every
        // request; ActiveAuthTable avoids scoped DI resolution when current_password is not invoked (+392 B / +352 B).
        Assert.True(closureToken <= 428, $"The token guard's closure route allocated {closureToken} B over the hand-written closure (bound 428 B).");
        Assert.True(closureSanctum <= 416, $"The Sanctum guard's closure route allocated {closureSanctum} B over the hand-written closure (bound 416 B).");
    }

    [Fact]
    public async Task Current_password_verifier_sees_active_auth_on_closure_routes()
    {
        const string apiToken = "ada-api-token-current-pw";
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var passwordHash = hasher.Make("s3cr3t-pass");
        var users = new InMemoryUserProvider<P1AllocationRegressionTests.P1AuthUser>(hasher,
        [
            new P1AllocationRegressionTests.P1AuthUser
            {
                Id = 1, Name = "Ada", Email = "ada@example.com", Password = passwordHash,
                ApiToken = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(apiToken))),
            },
        ], static u => u.Copy(), static (u, k) => k switch { "email" => u.Email, "api_token" => u.ApiToken, _ => null });
        using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddAppKey(AppKey);
                s.AddAuth(o =>
                {
                    o.Provider("users", users).TokenGuard("api", hash: true);
                    o.DefaultGuard = "api";
                });
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/closure/check-pw", static (sp, req) =>
                {
                    var verifier = sp.GetRequiredService<LaraNet.Core.Validation.ICurrentPasswordVerifier>();
                    var ok = verifier.Check("s3cr3t-pass", "api");
                    var bad = verifier.Check("wrong-pass", "api");
                    return ValueTask.FromResult(Response.Text($"{ok}:{bad}"));
                }, Requires.Auth("api"));
            }))
            .Build();

        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + apiToken };
        var response = await app.Kernel.HandleAsync(Request.Create("GET", "/closure/check-pw", headers: headers), CancellationToken.None);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("True:False", response.TextBody);
    }

    // ------------------------------------------------------------------------------------------- Sanctum's secret

    [Theory]
    [InlineData("secret")]
    [InlineData("")]
    [InlineData("a secret long enough to leave the stack buffer: 0123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789")]
    [InlineData("été 日本")]
    public void Sanctum_compares_the_secret_as_hash_equals_does(string secret)
    {
        var right = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret)));
        Assert.True(PersonalAccessTokens.MatchesSecret(right, secret));
        // hash_equals($stored, hash('sha256', $secret)) is false for anything but those exact 64 characters.
        Assert.False(PersonalAccessTokens.MatchesSecret(right.ToUpperInvariant(), secret));
        Assert.False(PersonalAccessTokens.MatchesSecret(right[..63], secret));
        Assert.False(PersonalAccessTokens.MatchesSecret(right + "0", secret));
        Assert.False(PersonalAccessTokens.MatchesSecret(right[..63] + "é", secret));
        Assert.False(PersonalAccessTokens.MatchesSecret(right[..63] + "g", secret));
        Assert.False(PersonalAccessTokens.MatchesSecret(new string('0', 64), secret));
        for (var i = 0; i < 64; i++)
        {
            // One character off anywhere: the comparison has no early exit, but every position must count.
            var chars = right.ToCharArray();
            chars[i] = chars[i] == '0' ? '1' : '0';
            Assert.False(PersonalAccessTokens.MatchesSecret(new string(chars), secret));
        }
    }

    [Fact]
    public void FixedTime_compares_every_byte_at_every_length()
    {
        var random = new Random(5);
        for (var length = 0; length <= 70; length++)
        {
            var left = new byte[length];
            random.NextBytes(left);
            Assert.True(FixedTime.AreEqual(left, (byte[])left.Clone()));
            for (var i = 0; i < length; i++)
            {
                var right = (byte[])left.Clone();
                right[i] ^= (byte)(1 << random.Next(8));
                Assert.False(FixedTime.AreEqual(left, right));
            }
            Assert.False(FixedTime.AreEqual(left, new byte[length + 1]));
        }
    }

    [Fact]
    public async Task Sanctum_tokens_read_back_from_the_store_keep_their_own_abilities()
    {
        var store = new InMemoryPersonalAccessTokenStore();
        var tokens = new PersonalAccessTokens(store, new AuthOptions());
        var all = await tokens.CreateTokenAsync("users", "1", "all");
        var some = await tokens.CreateTokenAsync("users", "1", "some", ["posts:read", "posts:write"]);
        var allCopy = (await store.FindAsync(all.AccessToken.Id))!;
        var someCopy = (await store.FindAsync(some.AccessToken.Id))!;
        Assert.Equal(["*"], allCopy.Abilities);
        Assert.True(allCopy.Can("anything"));
        Assert.Equal(["posts:read", "posts:write"], someCopy.Abilities);
        Assert.True(someCopy.Can("posts:write"));
        Assert.False(someCopy.Can("posts:delete"));
        Assert.False(someCopy.Can("*"));
        // A copy's abilities are read-only, and replacing them on the copy leaves the stored row alone.
        Assert.False(someCopy.Abilities is string[]);
        someCopy.Abilities = ["*"];
        Assert.Equal(["posts:read", "posts:write"], (await store.FindAsync(some.AccessToken.Id))!.Abilities);
        // The caller's list given to createToken is not the stored one either.
        var mine = new List<string> { "a" };
        var created = await tokens.CreateTokenAsync("users", "1", "mine", mine);
        mine.Add("b");
        Assert.Equal(["a"], (await store.FindAsync(created.AccessToken.Id))!.Abilities);
        Assert.Equal(created.AccessToken.Id, (await store.FindByHashAsync(created.AccessToken.Token))!.Id);
    }

    // ------------------------------------------------------------------------------------------- Argon2 kernels

    public static TheoryData<int> VectorKernels => new() { (int)Argon2.Kernel.Vector128Portable, (int)Argon2.Kernel.Vector128Native };

    [Fact]
    public void Argon2_known_answer_guard_falls_back_to_scalar_unless_the_vector_kernel_reproduces_RFC_9106()
    {
        // The real known-answer run, then a kernel that gives a wrong tag, one that throws and one on a machine
        // without accelerated vectors: anything but the exact RFC tag means the scalar kernel, never an exception.
        Assert.Equal(Argon2.Kernel.Vector128Native, Argon2.ChooseKernel(accelerated: true, Argon2.RunKnownAnswer));
        Assert.Equal(Argon2.Kernel.Scalar, Argon2.ChooseKernel(accelerated: true, static tag =>
        {
            Argon2.RunKnownAnswer(tag);
            tag[31] ^= 1;
        }));
        Assert.Equal(Argon2.Kernel.Scalar, Argon2.ChooseKernel(accelerated: true, static _ => throw new PlatformNotSupportedException()));
        Assert.Equal(Argon2.Kernel.Scalar, Argon2.ChooseKernel(accelerated: false, static _ => throw new InvalidOperationException("not run")));
    }

    [Fact]
    public void Argon2_runs_the_vector_kernel_where_vectors_are_accelerated()
    {
        output.WriteLine($"Auto = {Argon2.AutoKernel}, native ops = {Argon2.NativeOps}, Vector128 accelerated = {System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated}");
        Assert.Equal(System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated ? Argon2.Kernel.Vector128Native : Argon2.Kernel.Scalar, Argon2.AutoKernel);
    }

    [Theory]
    [MemberData(nameof(VectorKernels))]
    public void Argon2_vector_kernel_compresses_every_block_as_the_scalar_one(int kernel)
    {
        var random = new Random(9106 + kernel);
        var previous = new ulong[128];
        var reference = new ulong[128];
        var expected = new ulong[128];
        var actual = new ulong[128];
        for (var round = 0; round < 5_000; round++)
        {
            Fill(random, previous, round);
            Fill(random, reference, round + 1);
            Fill(random, expected, round + 2);
            expected.CopyTo(actual, 0);
            var withXor = (round & 1) == 1;
            Argon2.FillBlock(Argon2.Kernel.Scalar, previous, reference, expected, withXor);
            Argon2.FillBlock((Argon2.Kernel)kernel, previous, reference, actual, withXor);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"block {round} (withXor {withXor}) differs");

            // Address generation passes the same block as reference and destination.
            var aliasedExpected = (ulong[])reference.Clone();
            var aliasedActual = (ulong[])reference.Clone();
            Argon2.FillBlock(Argon2.Kernel.Scalar, previous, aliasedExpected, aliasedExpected, withXor: false);
            Argon2.FillBlock((Argon2.Kernel)kernel, previous, aliasedActual, aliasedActual, withXor: false);
            Assert.True(aliasedExpected.AsSpan().SequenceEqual(aliasedActual), $"aliased block {round} differs");
        }
    }

    // Random words, with edge patterns now and then: all zeros, all ones, and carries out of the low 32 bits.
    private static void Fill(Random random, ulong[] block, int round)
    {
        switch (round % 7)
        {
            case 3:
                Array.Fill(block, 0UL);
                break;
            case 5:
                Array.Fill(block, ulong.MaxValue);
                break;
            case 6:
                for (var i = 0; i < block.Length; i++)
                    block[i] = 0xFFFF_FFFFUL * (ulong)random.Next(1, 4);
                break;
            default:
                for (var i = 0; i < block.Length; i++)
                    block[i] = (ulong)random.NextInt64() ^ ((ulong)random.Next() << 63);
                break;
        }
    }

    [Theory]
    [MemberData(nameof(VectorKernels))]
    public void Argon2_vector_kernel_gives_the_scalar_tag_for_thousands_of_random_inputs(int kernel)
    {
        var random = new Random(19 + kernel);
        for (var round = 0; round < 2_000; round++)
        {
            var type = (Argon2Type)random.Next(3);
            var version = random.Next(4) == 0 ? Argon2.Version10 : Argon2.Version13;
            var lanes = random.Next(1, 5);
            var memory = 8 * lanes + random.Next(0, 48);
            var iterations = random.Next(1, 4);
            var password = Bytes(random, random.Next(0, 40));
            var salt = Bytes(random, random.Next(8, 33));
            var secret = random.Next(4) == 0 ? Bytes(random, random.Next(1, 33)) : [];
            var data = random.Next(4) == 0 ? Bytes(random, random.Next(1, 33)) : [];
            var length = random.Next(4) == 0 ? random.Next(65, 130) : random.Next(4, 65);
            var expected = new byte[length];
            var actual = new byte[length];
            Argon2.Hash(Argon2.Kernel.Scalar, type, version, password, salt, memory, iterations, lanes, expected, secret, data);
            Argon2.Hash((Argon2.Kernel)kernel, type, version, password, salt, memory, iterations, lanes, actual, secret, data);
            Assert.True(expected.AsSpan().SequenceEqual(actual),
                $"case {round}: {type} v{version} m={memory} t={iterations} p={lanes} tag {length} bytes differs");
        }
    }

    private static byte[] Bytes(Random random, int length)
    {
        var bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }

    [Theory]
    [InlineData((int)Argon2.Kernel.Scalar)]
    [InlineData((int)Argon2.Kernel.Vector128Portable)]
    [InlineData((int)Argon2.Kernel.Vector128Native)]
    public void Argon2_every_kernel_gives_the_RFC_9106_tags(int kernel)
    {
        // RFC 9106 section 5: password 32 x 0x01, salt 16 x 0x02, secret 8 x 0x03, associated data 12 x 0x04, m=32,
        // t=3, p=4, a 32-byte tag.
        var password = Enumerable.Repeat((byte)1, 32).ToArray();
        var salt = Enumerable.Repeat((byte)2, 16).ToArray();
        var secret = Enumerable.Repeat((byte)3, 8).ToArray();
        var data = Enumerable.Repeat((byte)4, 12).ToArray();
        foreach (var (type, tag) in new[]
        {
            (Argon2Type.Argon2d, "512b391b6f1162975371d30919734294f868e3be3984f3c1a13a4db9fabe4acb"),
            (Argon2Type.Argon2i, "c814d9d1dc7f37aa13f0d77f2494bda1c8de6b016dd388d29952a4c4672b6ce8"),
            (Argon2Type.Argon2id, "0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659"),
        })
        {
            var actual = new byte[32];
            Argon2.Hash((Argon2.Kernel)kernel, type, Argon2.Version13, password, salt, 32, 3, 4, actual, secret, data);
            Assert.Equal(tag, Convert.ToHexStringLower(actual));
        }
    }

    [Fact]
    public void Argon2_kernels_agree_at_Laravels_default_cost()
    {
        // 64 MiB, 4 passes, 1 lane: what a login runs. Every block of every pass goes through the kernel.
        var password = "correct horse battery staple"u8.ToArray();
        var salt = "somesaltsomesalt"u8.ToArray();
        var scalar = new byte[32];
        var vector = new byte[32];
        Argon2.Hash(Argon2.Kernel.Scalar, Argon2Type.Argon2id, Argon2.Version13, password, salt, 65536, 4, 1, scalar);
        Argon2.Hash(Argon2.Kernel.Vector128Native, Argon2Type.Argon2id, Argon2.Version13, password, salt, 65536, 4, 1, vector);
        Assert.Equal(Convert.ToHexStringLower(scalar), Convert.ToHexStringLower(vector));
    }
}
