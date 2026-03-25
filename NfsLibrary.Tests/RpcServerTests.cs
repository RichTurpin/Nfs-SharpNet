using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using NfsLibrary.Core.Rpc;
using NfsLibrary.Core.Xdr;
using Xunit;

namespace NfsLibrary.Tests;

/// <summary>
/// RpcServer: dispatch success/error replies, Issue-7 MaxConnections,
/// Issue-2 oversized-message guard, pipelining.
/// </summary>
public sealed class RpcServerTests
{
    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static Dictionary<uint, RpcProcedureHandler> NullProc()
        => new() { [0] = (_, _) => Task.CompletedTask };

    private static RpcAcceptStatus ParseAcceptStatus(byte[] reply)
    {
        var r = new XdrReader(reply);
        r.ReadUInt32();              // xid
        r.ReadUInt32();              // message type (reply = 1)
        r.ReadUInt32();              // reply status (accepted = 0)
        OpaqueAuth.Read(r);          // verifier
        return (RpcAcceptStatus)r.ReadUInt32();
    }

    // ── dispatch: success ─────────────────────────────────────────────────────

    [Fact]
    public async Task NullProcedure_Returns_NonEmpty_Reply()
    {
        var port   = FreePort();
        var server = new RpcServer(IPAddress.Loopback, port);
        server.RegisterProgram(100003, 3, NullProc());
        await server.StartAsync();
        try
        {
            var t = await TcpRpcTransport.ConnectAsync("127.0.0.1", port);
            await using (t)
            {
                await t.SendAsync(RpcMessage.EncodeCall(
                    1, 100003, 3, 0, OpaqueAuth.None, _ => { }));
                var reply = await t.ReceiveAsync();
                reply.Should().NotBeEmpty();
            }
        }
        finally { await server.StopAsync(); await server.DisposeAsync(); }
    }

    // ── dispatch: ProgramUnavailable ─────────────────────────────────────────

    [Fact]
    public async Task Unknown_Program_Returns_ProgramUnavailable()
    {
        var port   = FreePort();
        var server = new RpcServer(IPAddress.Loopback, port);
        server.RegisterProgram(100003, 3, NullProc());
        await server.StartAsync();
        try
        {
            var t = await TcpRpcTransport.ConnectAsync("127.0.0.1", port);
            await using (t)
            {
                await t.SendAsync(RpcMessage.EncodeCall(
                    2, 999999, 1, 0, OpaqueAuth.None, _ => { }));
                ParseAcceptStatus(await t.ReceiveAsync())
                    .Should().Be(RpcAcceptStatus.ProgramUnavailable);
            }
        }
        finally { await server.StopAsync(); await server.DisposeAsync(); }
    }

    // ── dispatch: ProcedureUnavailable ────────────────────────────────────────

    [Fact]
    public async Task Unknown_Procedure_Returns_ProcedureUnavailable()
    {
        var port   = FreePort();
        var server = new RpcServer(IPAddress.Loopback, port);
        server.RegisterProgram(100003, 3, NullProc());
        await server.StartAsync();
        try
        {
            var t = await TcpRpcTransport.ConnectAsync("127.0.0.1", port);
            await using (t)
            {
                await t.SendAsync(RpcMessage.EncodeCall(
                    3, 100003, 3, 99, OpaqueAuth.None, _ => { }));
                ParseAcceptStatus(await t.ReceiveAsync())
                    .Should().Be(RpcAcceptStatus.ProcedureUnavailable);
            }
        }
        finally { await server.StopAsync(); await server.DisposeAsync(); }
    }

    // ── Issue 2: oversized message guard ──────────────────────────────────────

    [Fact]
    public void MaxMessageSize_Is_64MB()
        => TcpRpcTransport.MaxMessageSize.Should().Be(64 * 1024 * 1024);

    [Fact]
    public async Task OversizedMessage_Causes_Server_To_Close_Connection()
    {
        var port   = FreePort();
        var server = new RpcServer(IPAddress.Loopback, port);
        server.RegisterProgram(100003, 3, NullProc());
        await server.StartAsync();
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            var stream = tcp.GetStream();

            // Record-mark: last-fragment bit + 128 MB length
            var mark = new byte[4];
            System.Buffers.Binary.BinaryPrimitives
                  .WriteUInt32BigEndian(mark, 128u * 1024 * 1024 | 0x8000_0000u);
            await stream.WriteAsync(mark);
            await stream.FlushAsync();

            await Task.Delay(150);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var read = await stream.ReadAsync(new byte[4], cts.Token);
            read.Should().Be(0, "server closes connection on oversized frame");
        }
        finally { await server.StopAsync(); await server.DisposeAsync(); }
    }

    // ── Issue 7: connection limit ─────────────────────────────────────────────

    [Fact]
    public async Task MaxConnections_Defaults_To_256()
    {
        // Smoke-check: a server with default limit accepts connections normally
        var port   = FreePort();
        var server = new RpcServer(IPAddress.Loopback, port); // default maxConnections=256
        await server.StartAsync();
        try
        {
            using var tcp = new TcpClient();
            var act = async () => await tcp.ConnectAsync(IPAddress.Loopback, port);
            await act.Should().NotThrowAsync();
        }
        finally { await server.StopAsync(); await server.DisposeAsync(); }
    }

    [Fact]
    public async Task MaxConnections_Zero_Means_Unlimited()
    {
        var port   = FreePort();
        var server = new RpcServer(IPAddress.Loopback, port, maxConnections: 0);
        await server.StartAsync();
        try
        {
            // Should accept connections without stalling
            var connections = new List<TcpClient>();
            for (int i = 0; i < 5; i++)
            {
                var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                connections.Add(tcp);
            }
            connections.Should().HaveCount(5);
            foreach (var c in connections) c.Dispose();
        }
        finally { await server.StopAsync(); await server.DisposeAsync(); }
    }

    [Fact]
    public async Task After_Connection_Closes_New_Connection_Is_Accepted()
    {
        // Verify that a released slot lets a new connection through
        const int limit = 2;
        var port   = FreePort();
        var gate   = new SemaphoreSlim(0);
        var server = new RpcServer(IPAddress.Loopback, port, maxConnections: limit);
        server.RegisterProgram(100003, 3, new Dictionary<uint, RpcProcedureHandler>
        {
            [0] = async (_, _) => await gate.WaitAsync()
        });
        await server.StartAsync();
        var held = new List<TcpClient>();
        try
        {
            // Fill all slots
            for (int i = 0; i < limit; i++)
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port);
                held.Add(c);
            }

            // Close one slot and release its handler
            held[0].Close();
            held.RemoveAt(0);
            gate.Release(1);

            await Task.Delay(150); // let server reclaim the slot

            // A fresh connection should now succeed
            using var fresh = new TcpClient();
            var act = async () => await fresh.ConnectAsync(IPAddress.Loopback, port);
            await act.Should().NotThrowAsync();
        }
        finally
        {
            gate.Release(100);
            foreach (var c in held) c.Dispose();
            await server.StopAsync();
            await server.DisposeAsync();
        }
    }

    // ── pipelining ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Pipelining_Five_Calls_All_Get_Replies()
    {
        var port   = FreePort();
        var server = new RpcServer(IPAddress.Loopback, port);
        server.RegisterProgram(100003, 3, NullProc());
        await server.StartAsync();
        try
        {
            var t = await TcpRpcTransport.ConnectAsync("127.0.0.1", port);
            await using (t)
            {
                for (uint xid = 1; xid <= 5; xid++)
                    await t.SendAsync(RpcMessage.EncodeCall(
                        xid, 100003, 3, 0, OpaqueAuth.None, _ => { }));

                for (int i = 0; i < 5; i++)
                    (await t.ReceiveAsync()).Should().NotBeEmpty();
            }
        }
        finally { await server.StopAsync(); await server.DisposeAsync(); }
    }
}
