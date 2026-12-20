using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Persistence;

namespace WebApi.IntegrationTests.PostgreSql;

// One unpooled session to the fixture only. Withhold CommandComplete and wait for
// ReadyForQuery (idle) before closing TCP, so Npgsql never receives the successful reply.
internal static class LostCommitReply
{
    internal static async Task RunAsync(ApplicationDbContext db, int commitNumber, Func<Task> operation,
        CancellationToken token)
    {
        var target = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var relay = RelayAsync(listener, target, commitNumber, budget.Token);
        db.Database.SetConnectionString(new NpgsqlConnectionStringBuilder(target.ConnectionString)
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Pooling = false, SslMode = SslMode.Disable
        }.ConnectionString);
        try
        {
            // Keep reservation, authorization and completion on the same connection.
            await db.Database.OpenConnectionAsync(budget.Token);
            await operation();
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            await budget.CancelAsync();
            await relay;
        }
    }

    private static async Task RelayAsync(TcpListener listener, NpgsqlConnectionStringBuilder target,
        int commitNumber, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        listener.Stop();
        using var server = new TcpClient { NoDelay = true };
        await server.ConnectAsync(target.Host!, target.Port, token);
        client.NoDelay = true;
        var input = server.GetStream();
        var output = client.GetStream();
        using var forwarding = CancellationTokenSource.CreateLinkedTokenSource(token);
        var requests = output.CopyToAsync(input, forwarding.Token);
        try
        {
            var header = new byte[5];
            while (true)
            {
                await input.ReadExactlyAsync(header, token);
                var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1)) - 4;
                Assert.InRange(length, 0, 1024 * 1024);
                var data = new byte[length];
                await input.ReadExactlyAsync(data, token);
                // Activation is a single implicit transaction. The other paths use explicit COMMIT.
                if (header[0] == 'C' && (commitNumber == 0
                        ? data.AsSpan().SequenceEqual("UPDATE 1\0"u8)
                        : data.AsSpan().SequenceEqual("COMMIT\0"u8) && --commitNumber == 0))
                {
                    await input.ReadExactlyAsync(header, token);
                    Assert.Equal((byte)'Z', header[0]);
                    Assert.Equal(5, BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1)));
                    await input.ReadExactlyAsync(header.AsMemory(0, 1), token);
                    Assert.Equal((byte)'I', header[0]);
                    return;
                }
                await output.WriteAsync(header, token);
                await output.WriteAsync(data, token);
            }
        }
        finally
        {
            await forwarding.CancelAsync();
            try { await requests; }
            catch (OperationCanceledException) when (forwarding.IsCancellationRequested) { }
        }
    }
}
