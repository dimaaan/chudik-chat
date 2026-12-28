namespace ChudikChat.Core.Discovery;

/// <summary>Чем обнаружение на этой машине отличается от обычного.</summary>
public sealed record DiscoveryOptions
{
    /// <summary>
    /// Обходиться без рассылки: звать соседей поштучно, каждого по его адресу.
    /// </summary>
    /// <remarks>
    /// Так живёт iPhone. Рассылку на группу и на широковещательный адрес — и отправку,
    /// и приём — iOS отдаёт только приложениям с разрешением
    /// <c>com.apple.developer.networking.multicast</c>, а выдаёт его Apple, по заявке.
    /// Отправке на обычный адрес хватает согласия человека на доступ к локальной сети.
    ///
    /// Соседям обновляться не нужно: на поштучный HELLO отвечала и первая сборка.
    /// </remarks>
    public bool UnicastOnly { get; init; } = OperatingSystem.IsIOS() && !OperatingSystem.IsMacCatalyst();

    // Дальше — то, что подменяют только тесты: настоящую сеть они обходить не должны,
    // а ждать настоящих пауз им незачем.

    /// <summary>Откуда брать интерфейсы.</summary>
    public Func<IReadOnlyList<NetworkAdapter>> Adapters { get; init; } = InterfaceScanner.ScanPreferred;

    /// <summary>Как часто напоминать о себе.</summary>
    public TimeSpan AnnouncePeriod { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Через сколько повторить первый обход подсети. Дальше пауза удваивается.</summary>
    public TimeSpan FirstSweepPause { get; init; } = TimeSpan.FromSeconds(2);
}
