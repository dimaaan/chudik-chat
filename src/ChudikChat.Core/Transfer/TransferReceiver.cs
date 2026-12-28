using System.Buffers;
using System.Net.Sockets;
using ChudikChat.Core.Wire;

namespace ChudikChat.Core.Transfer;

/// <summary>
/// Принимающая половина передачи. Вызывается уже после согласия пользователя
/// и после создания отдельной папки под эту передачу.
/// </summary>
/// <remarks>
/// Отправитель недоверенный, поэтому здесь три рубежа: путь каждой записи проходит
/// <see cref="PathSanitizer"/>, содержимое пишется во временный <c>.part</c> и переименовывается
/// только целиком, а сама папка назначения создана пустой и принадлежит только этой передаче.
/// </remarks>
public static class TransferReceiver
{
    public const int BufferBytes = 256 * 1024;

    /// <summary>Сколько после отказа ждём, пока отправитель прочтёт причину и закроет соединение.</summary>
    public static readonly TimeSpan RefusalGrace = TimeSpan.FromSeconds(5);

    /// <summary>Почему принятая передача не началась: на том конце уже никого.</summary>
    public const string SenderGone = "отправитель не дождался ответа";

    /// <summary>
    /// Отвечает на предложение. <c>false</c> — отвечать уже некому, см. <see cref="SenderGone"/>.
    /// </summary>
    /// <remarks>
    /// Человек решает минуты, а то и часы, и отправитель за это время мог отменить передачу,
    /// устать ждать или упасть. Соединение тогда закрыто, но заметить это было некому:
    /// пока решение не принято, из него никто не читает.
    ///
    /// Пропавший из сети закрыть соединение не успел, и ответ уходит ему как живому.
    /// Сброс приходит следом, и узнаёт о нём уже <see cref="RunAsync"/>.
    /// </remarks>
    public static async Task<bool> AnswerAsync(Stream stream, TransferDecisionFrame answer, CancellationToken ct)
    {
        try
        {
            // До ответа отправитель молчит. Чтение, которое готово завершиться, когда читать
            // нечего, бывает только у соединения, которое он закрыл.
            if (stream is NetworkStream { Socket: var socket }
                && socket.Poll(0, SelectMode.SelectRead)
                && socket.Available == 0)
                return false;

            await FrameCodec.WriteAsync(stream, answer, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or SocketException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Сообщает отправителю, почему приём сорвался, — так, чтобы причина до него дошла.
    /// Не бросает: соединение к этому моменту может быть уже порвано.
    /// </summary>
    /// <remarks>
    /// Записать ErrorFrame и закрыть сокет мало. Отправитель в это время ещё льёт данные,
    /// и закрытие сокета, в котором остались непрочитанные байты, система превращает в сброс.
    /// Сброс же выбрасывает всё, что лежало у отправителя непрочитанным, — вместе с причиной.
    /// Поэтому после кадра закрываем только свою половину и дочитываем входящее, пока
    /// отправитель не закроет соединение сам. Нынешний закрывает, едва прочтёт причину;
    /// прежние сборки читают ответ, только дописав всё, — их ждём не дольше
    /// <see cref="RefusalGrace"/>, и они получают тот же сброс, что и раньше.
    /// </remarks>
    public static async Task RefuseAsync(Stream stream, string reason)
    {
        using var grace = new CancellationTokenSource(RefusalGrace);
        var sink = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await FrameCodec.WriteAsync(stream, new ErrorFrame { Reason = reason }, grace.Token)
                .ConfigureAwait(false);

            if (stream is NetworkStream network)
                network.Socket.Shutdown(SocketShutdown.Send);

            while (await stream.ReadAsync(sink, grace.Token).ConfigureAwait(false) > 0)
            {
                // Содержимое не нужно: читаем только для того, чтобы закрытие не стало сбросом.
            }
        }
        catch
        {
            // Отправитель ушёл, соединение порвано или терпение вышло. Сокет закроет
            // вызывающий, как и раньше; сделать здесь больше нечего.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sink);
        }
    }

    public static async Task RunAsync(
        Stream stream,
        TransferOfferFrame offer,
        string destinationRoot,
        Action<long> onBytesReceived,
        Action<int> onEntryCompleted,
        CancellationToken ct)
    {
        TransferLiveness.Watch(stream);

        var seen = new HashSet<string>(
            PathSanitizer.PathComparison == StringComparison.Ordinal
                ? StringComparer.Ordinal
                : StringComparer.OrdinalIgnoreCase);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            var expectedIndex = 0;
            var receivedBytes = 0L;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                WireFrame? frame;
                try
                {
                    frame = await FrameCodec.ReadAsync(stream, ct).ConfigureAwait(false);
                }
                catch (IOException e) when (expectedIndex == 0 && !ct.IsCancellationRequested)
                {
                    // Сброс вместо первой же записи — это ответ на наше согласие.
                    // Посреди передачи он значит другое, и там текст ошибки остаётся как есть.
                    throw new ProtocolException(SenderGone, e);
                }

                if (frame is TransferEndFrame end)
                {
                    if (end.TransferId != offer.TransferId)
                        throw new ProtocolException("завершение относится к чужой передаче");

                    return;
                }

                if (frame is null)
                    throw new ProtocolException("отправитель закрыл соединение, не завершив передачу");

                if (frame is not TransferEntryFrame entry)
                    throw new ProtocolException($"вместо записи пришёл {frame.GetType().Name}");

                // Отправитель обещал определённое количество записей и байт.
                // Без этой проверки он мог бы лить поток бесконечно.
                if (expectedIndex >= offer.EntryCount)
                    throw new ProtocolException($"записей больше обещанных {offer.EntryCount}");

                if (entry.Index != expectedIndex)
                    throw new ProtocolException($"запись №{entry.Index}, ожидалась №{expectedIndex}");

                var segments = PathSanitizer.Validate(entry.RelativePath);
                if (!seen.Add(string.Join('/', segments)))
                    throw new ProtocolException($"путь встречается дважды: «{entry.RelativePath}»");

                var destination = PathSanitizer.Resolve(destinationRoot, entry.RelativePath);

                if (entry.IsDirectory)
                {
                    if (entry.Size != 0)
                        throw new ProtocolException("у папки заявлен ненулевой размер");

                    Directory.CreateDirectory(PathSanitizer.ForFileSystem(destination));
                }
                else
                {
                    if (entry.Size < 0)
                        throw new ProtocolException($"отрицательный размер записи: {entry.Size}");

                    receivedBytes += entry.Size;
                    if (receivedBytes > offer.TotalBytes)
                        throw new ProtocolException($"байтов больше обещанных {offer.TotalBytes}");

                    await ReceiveFileAsync(stream, destination, entry.Size, buffer, onBytesReceived, ct)
                        .ConfigureAwait(false);
                }

                expectedIndex++;
                onEntryCompleted(expectedIndex);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task ReceiveFileAsync(
        Stream stream,
        string destination,
        long size,
        byte[] buffer,
        Action<long> onBytesReceived,
        CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(PathSanitizer.ForFileSystem(directory));

        var partial = PathSanitizer.ForFileSystem(destination + ".part");
        var final = PathSanitizer.ForFileSystem(destination);

        try
        {
            // CreateNew, а не Create: если по этому пути что-то есть — а в свежей папке
            // быть не может — лучше громко упасть, чем писать сквозь чужую ссылку.
            await using (var file = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                PreallocationSize = size,
                BufferSize = 0,
            }))
            {
                var remaining = size;
                while (remaining > 0)
                {
                    var chunk = (int)Math.Min(buffer.Length, remaining);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, chunk), ct).ConfigureAwait(false);

                    if (read == 0)
                        throw new ProtocolException("поток оборвался внутри файла");

                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    remaining -= read;
                    onBytesReceived(read);
                }
            }

            // Переименование — единственный момент, когда файл становится «настоящим».
            // Поэтому недописанного файла, выглядящего целым, не бывает.
            File.Move(partial, final, overwrite: false);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Уборка по возможности: папку целиком всё равно удалит вызывающий.
        }
        catch (UnauthorizedAccessException)
        {
            // Там же.
        }
    }
}
