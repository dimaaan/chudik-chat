using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ChudikChat.Core;
using ChudikChat.Core.Discovery;
using ChudikChat.Core.Model;
using ChudikChat.Core.Wire;

namespace ChudikChat.Core.Tests;

/// <summary>
/// Поиск соседей так, как его ведёт iPhone: без рассылки, каждого по его адресу.
/// </summary>
/// <remarks>
/// Настоящая сеть не нужна. Подсетью служит кусок 127.0.0.0/8 — на Windows и Linux
/// петле принадлежит весь этот диапазон, — а соседями — сокеты на его адресах.
/// Поэтому, в отличие от <see cref="DiscoveryTests"/>, эти проверки идут и в CI.
/// </remarks>
public class UnicastDiscoveryTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>Подсеть 127.0.0.0/29: адреса с первого по шестой, свой — первый.</summary>
    private static readonly NetworkAdapter Loopback = Adapter("127.0.0.1", "255.255.255.248");

    [Fact]
    public async Task A_neighbour_is_found_by_calling_its_address()
    {
        using var neighbour = new Neighbour("127.0.0.2");
        await using var phone = new ChatEngine(Options(() => [Loopback])) { LocalDisplayName = "Телефон" };

        var appeared = NextPeer(phone);
        await phone.StartAsync();

        var hello = await neighbour.HearAsync(phone.LocalId, DiscoveryKind.Hello);
        Assert.Equal("Телефон", hello.DisplayName);
        Assert.Equal(phone.ListenPort, hello.ListenPort);

        // Сосед отвечает лично, на тот же сокет, с которого его позвали.
        var peer = await appeared.WaitAsync(Patience);
        Assert.Equal(neighbour.Id, peer.Id);
        Assert.Equal(IPAddress.Parse("127.0.0.2"), peer.PrimaryEndpoint!.Address);
    }

    /// <summary>
    /// Ни одной датаграммы на широковещательный адрес: на iPhone её не пропустит система.
    /// </summary>
    [Fact]
    public async Task Nothing_is_sent_to_the_broadcast_address()
    {
        using var everyone = new Neighbour("127.0.0.7", answers: false);
        using var last = new Neighbour("127.0.0.6");
        await using var phone = new ChatEngine(Options(() => [Loopback]));

        Assert.Equal(IPAddress.Parse("127.0.0.7"), Loopback.DirectedBroadcast);

        await phone.StartAsync();

        // Шестой адрес обходится последним. Второе приветствие к нему значит, что и повтор
        // знакомым уже был, — а рассылка, будь она, шла бы вместе с первым.
        await last.HearAsync(phone.LocalId, DiscoveryKind.Hello);
        await last.HearAsync(phone.LocalId, DiscoveryKind.Hello);
        await phone.SuspendAsync();
        await last.HearAsync(phone.LocalId, DiscoveryKind.Bye);

        Assert.DoesNotContain(everyone.Heard, x => x.PeerId == phone.LocalId);
    }

    /// <summary>
    /// Знакомому напоминаем о себе, даже если обходом подсети до него не дойти:
    /// он мог быть добавлен по адресу.
    /// </summary>
    [Fact]
    public async Task A_known_peer_outside_the_subnet_keeps_hearing_us()
    {
        using var far = new Neighbour("127.0.0.66");
        await using var phone = new ChatEngine(Options(() => [Loopback]));

        var appeared = NextPeer(phone);
        await phone.StartAsync();

        // Обходом его не найти, поэтому первым зовёт он. Повторяем: движок открывает сокет
        // не раньше, чем вернулся StartAsync, и первый зов может уйти в пустоту.
        for (var i = 0; i < 50 && !appeared.IsCompleted; i++)
        {
            await far.CallAsync(IPAddress.Loopback);
            await Task.WhenAny(appeared, Task.Delay(100));
        }

        Assert.Equal(far.Id, (await appeared.WaitAsync(Patience)).Id);

        await far.HearAsync(phone.LocalId, DiscoveryKind.Hello);
    }

    /// <summary>
    /// Телефон перешёл в другую сеть. Очередного обхода ждать нельзя — здесь его и не будет:
    /// пауза до него час, и найти соседа можно, только заметив смену адреса.
    /// </summary>
    [Fact]
    public async Task A_new_network_is_searched_at_once()
    {
        IReadOnlyList<NetworkAdapter> adapters = [];

        using var neighbour = new Neighbour("127.0.0.18");
        await using var phone = new ChatEngine(
            Options(() => Volatile.Read(ref adapters)) with { FirstSweepPause = TimeSpan.FromHours(1) });

        var trouble = NextDiagnostic(phone);
        await phone.StartAsync();

        // Без сети человек видит причину, а не просто пустой список.
        Assert.Contains("нет локальной сети", await trouble.WaitAsync(Patience));

        Volatile.Write(ref adapters, [Adapter("127.0.0.17", "255.255.255.248")]);
        await neighbour.HearAsync(phone.LocalId, DiscoveryKind.Hello);
    }

    /// <summary>
    /// Размер обхода. Маска /22 — ровно тот предел, до которого обходим подсеть целиком.
    /// </summary>
    [Theory]
    [InlineData("255.255.255.0", false, 253)]
    [InlineData("255.255.252.0", false, 1021)]
    [InlineData("255.255.0.0", false, 0)]
    [InlineData("255.255.0.0", true, 253)]
    [InlineData("255.255.255.255", true, 0)]
    [InlineData("255.255.255.254", true, 0)]
    public async Task A_sweep_covers_the_subnet_within_reason(string mask, bool unicastOnly, int expected)
    {
        var options = new DiscoveryOptions
        {
            UnicastOnly = unicastOnly,
            Adapters = () => [Adapter("127.77.1.5", mask)],
        };

        using var service = new UdpDiscoveryService(
            () => new LocalBeacon(PeerId.New(), "Телефон", 51234),
            _ => { },
            _ => { },
            options: options);

        using var stop = new CancellationTokenSource();
        var run = service.RunAsync(stop.Token);

        Assert.Equal(expected, await service.SweepAsync(CancellationToken.None));

        await stop.CancelAsync();
        await run.WaitAsync(Patience);
    }

    private static DiscoveryOptions Options(Func<IReadOnlyList<NetworkAdapter>> adapters) => new()
    {
        UnicastOnly = true,
        Adapters = adapters,
        AnnouncePeriod = TimeSpan.FromMilliseconds(100),
        FirstSweepPause = TimeSpan.FromMilliseconds(200),
    };

    private static NetworkAdapter Adapter(string address, string mask) => new()
    {
        InterfaceIndex = 1,
        Address = IPAddress.Parse(address),
        Mask = IPAddress.Parse(mask),
        Name = "петля",
        Description = "петля",
        IsLikelyVirtual = false,
    };

    private static Task<PeerSnapshot> NextPeer(ChatEngine engine)
    {
        var source = new TaskCompletionSource<PeerSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.PeerAppeared += peer => source.TrySetResult(peer);
        return source.Task;
    }

    private static Task<string> NextDiagnostic(ChatEngine engine)
    {
        var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Diagnostic += text => source.TrySetResult(text);
        return source.Task;
    }

    /// <summary>
    /// Сосед на отдельном адресе: слушает порт обнаружения и на HELLO отвечает лично,
    /// как это делает любая выпущенная сборка.
    /// </summary>
    private sealed class Neighbour : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<DiscoveryDatagram> _heard = [];
        private readonly SemaphoreSlim _arrived = new(0);
        private readonly bool _answers;
        private int _taken;

        public Neighbour(string address, bool answers = true)
        {
            _answers = answers;

            // На том же порту слушает сам движок, на всех адресах разом.
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _socket.Bind(new IPEndPoint(IPAddress.Parse(address), ProtocolConstants.DiscoveryPort));

            _ = Task.Run(ListenAsync);
        }

        public PeerId Id { get; } = PeerId.New();

        public IReadOnlyList<DiscoveryDatagram> Heard
        {
            get
            {
                lock (_heard)
                    return _heard.ToArray();
            }
        }

        /// <summary>Дожидается следующей датаграммы такого вида от этого пира. Чужие пропускает.</summary>
        public async Task<DiscoveryDatagram> HearAsync(PeerId from, DiscoveryKind kind)
        {
            using var patience = new CancellationTokenSource(Patience);

            while (true)
            {
                await _arrived.WaitAsync(patience.Token);

                DiscoveryDatagram datagram;
                lock (_heard)
                    datagram = _heard[_taken++];

                if (datagram.PeerId == from && datagram.Kind == kind)
                    return datagram;
            }
        }

        public async Task CallAsync(IPAddress address) =>
            await SendAsync(DiscoveryKind.Hello, new IPEndPoint(address, ProtocolConstants.DiscoveryPort));

        public void Dispose()
        {
            _stop.Cancel();
            _socket.Dispose();
        }

        private async Task SendAsync(DiscoveryKind kind, IPEndPoint target)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new DiscoveryDatagram { Kind = kind, PeerId = Id, DisplayName = "Сосед", ListenPort = 51234 },
                typeof(DiscoveryDatagram),
                DiscoveryJsonContext.Default);

            await _socket.SendToAsync(payload, SocketFlags.None, target, _stop.Token);
        }

        private async Task ListenAsync()
        {
            var buffer = new byte[8192];

            while (!_stop.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await _socket.ReceiveFromAsync(
                        buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                }
                catch (SocketException)
                {
                    continue;
                }
                catch (Exception)
                {
                    return;
                }

                var datagram = (DiscoveryDatagram)JsonSerializer.Deserialize(
                    buffer.AsSpan(0, received.ReceivedBytes), typeof(DiscoveryDatagram), DiscoveryJsonContext.Default)!;

                lock (_heard)
                    _heard.Add(datagram);

                _arrived.Release();

                if (_answers && datagram.Kind == DiscoveryKind.Hello)
                    await SendAsync(DiscoveryKind.Announce, (IPEndPoint)received.RemoteEndPoint);
            }
        }
    }
}
