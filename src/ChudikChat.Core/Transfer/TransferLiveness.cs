using System.Net.Sockets;

namespace ChudikChat.Core.Transfer;

/// <summary>
/// Замечает, что собеседник пропал посреди передачи, не закрыв соединение:
/// уснул, потерял Wi-Fi, остался без питания.
/// </summary>
/// <remarks>
/// Тот, кто пишет, узнаёт об этом и так: его данные никто не подтверждает. А тот, кто
/// только читает, — получатель или отправитель в ожидании подтверждения — ждал бы вечно,
/// и всё это время приложение не давало бы компьютеру уснуть.
///
/// Проверяет система, а не срок на чтение: на её пробы отвечает система на той стороне.
/// Медленный диск или файл, который ещё качается из облака, пропажей не выглядят,
/// а прежние сборки о пробах знать не обязаны.
///
/// Включается только на саму пересылку. Пока человек решает, принимать ли её, короткая
/// пропажа сети предложению не мешает, и рвать соединение незачем.
/// </remarks>
internal static class TransferLiveness
{
    // Вместе — минута тишины. Меньше нельзя: Wi-Fi, переходящий с точки на точку,
    // молчит секунды, и живую передачу это обрывать не должно.
    private const int IdleSeconds = 30;
    private const int ProbeIntervalSeconds = 10;
    private const int ProbeCount = 3;

    public static void Watch(Stream stream)
    {
        if (stream is not NetworkStream { Socket: var socket })
            return;

        try
        {
            // Сроки раньше самого флага: с ним одним система ждала бы свои два часа.
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, IdleSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, ProbeIntervalSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, ProbeCount);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch (SocketException)
        {
            // Соединение уже порвано. Причину назовёт первое же чтение или запись.
        }
    }
}
