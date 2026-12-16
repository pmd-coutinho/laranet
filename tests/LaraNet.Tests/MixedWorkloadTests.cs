using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests;

public sealed class MixedWorkloadTests
{
    [Fact]
    public async Task ReceiverKeepsOneEffectAcrossProcessLifetimes()
    {
        await using var schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Database=laranet_test");
        await using var db = NpgsqlDataSource.Create(schema.ConnectionString);
        await using var create = db.CreateCommand(MixedWorkloadReceiver.CreateTable);
        await create.ExecuteNonQueryAsync();

        var message = new PublicationNotificationMessage(Guid.NewGuid(), 1, "post", "Title", "post.published", DateTimeOffset.UtcNow, 1);
        await new MixedWorkloadReceiver(db).DeliverAsync(message);
        await using var fresh = NpgsqlDataSource.Create(schema.ConnectionString);
        await new MixedWorkloadReceiver(fresh).DeliverAsync(message with { Attempt = 2 });
        await using var effects = fresh.CreateCommand("SELECT event_id FROM receiver_effects");
        await using var rows = await effects.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal(message.EventId, rows.GetGuid(0));
        Assert.False(await rows.ReadAsync());
    }
}
