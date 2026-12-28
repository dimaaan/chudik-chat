using System.Buffers;
using ChudikChat.Core.Wire;

namespace ChudikChat.Core.Transfer;

/// <summary>Получатель отказался принимать передачу.</summary>
public sealed class TransferDeclinedException(string? reason)
    : Exception(reason is null ? "получатель отказался" : $"получатель отказался: {reason}")
{
    public string? Reason { get; } = reason;
}

/// <summary>
/// Отправляющая половина передачи. Работает поверх уже установленного соединения,
/// на котором обе стороны представились.
/// </summary>
/// <remarks>
/// Согласившись, получатель пишет в соединение ровно один кадр: подтверждение после End
/// или ErrorFrame — в любой момент, как только приём у него сорвался. Этот кадр слушается
/// всё время отправки, а не после последнего байта. Иначе причина лежала бы непрочитанной,
/// пока дописываются гигабайты, и до отправителя так и не доходила: получатель тем временем
/// закрывал соединение, система отвечала на наши данные сбросом, и от отмены на той стороне,
/// нехватки места или закрытого там Чудика оставалось одно «удалённый хост разорвал соединение».
/// </remarks>
public static class TransferSender
{
    public const int BufferBytes = 256 * 1024;

    /// <summary>Сколько ждём решения человека на той стороне.</summary>
    public static readonly TimeSpan DecisionTimeout = TimeSpan.FromMinutes(5);

    public static async Task RunAsync(
        Stream stream,
        Guid transferId,
        ITransferSource source,
        TransferSummary summary,
        Action<long> onBytesSent,
        Action<int> onEntryCompleted,
        CancellationToken ct)
    {
        await FrameCodec.WriteAsync(stream, new TransferOfferFrame
        {
            TransferId = transferId,
            RootName = source.RootName,
            IsDirectory = source.IsDirectory,
            EntryCount = summary.EntryCount,
            FileCount = summary.FileCount,
            TotalBytes = summary.TotalBytes,
        }, ct).ConfigureAwait(false);

        await ReadDecisionAsync(stream, transferId, ct).ConfigureAwait(false);
        TransferLiveness.Watch(stream);

        // Читать NetworkStream и писать в него можно одновременно, если читатель один
        // и писатель один. Здесь так и есть: читает только слушатель, пишет только отправка.
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var listening = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var reply = ListenAsync(stream, sending, listening.Token);

        try
        {
            await SendEntriesAsync(stream, transferId, source, onBytesSent, onEntryCompleted, sending.Token)
                .ConfigureAwait(false);
        }
        catch (Exception) when (sending.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Отправку остановил ответ получателя. Объяснение — в нём, а не в нашем
            // исключении, где в лучшем случае «операция отменена». Разбор ниже.
        }
        catch
        {
            // Сорвались мы сами: источник не читается, соединение порвалось или нас отменили.
            // Слушателя гасим и дожидаемся: до тех пор он держит поток и трогает sending.
            await listening.CancelAsync().ConfigureAwait(false);
            await ((Task)reply).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        // Подтверждение получатель шлёт, только прочитав End, поэтому оно — успех, даже если
        // завершение нашей последней записи система сообщила уже после его прихода.
        var frame = await reply.ConfigureAwait(false);
        if (frame is AckFrame ack && ack.MessageId == transferId)
            return;

        throw frame switch
        {
            ErrorFrame error => new ProtocolException($"получатель не принял передачу: {error.Reason}"),
            AckFrame other => new ProtocolException($"подтверждение чужой передачи {other.MessageId:N}"),
            null => new ProtocolException("получатель закрыл соединение, не подтвердив приём"),
            _ => new ProtocolException($"вместо подтверждения пришёл {frame.GetType().Name}"),
        };
    }

    /// <summary>
    /// Ждёт единственный кадр получателя. Что бы ни пришло — отказ, обрыв или подтверждение, —
    /// писать дальше незачем, поэтому отправка останавливается сразу.
    /// </summary>
    private static async Task<WireFrame?> ListenAsync(
        Stream stream,
        CancellationTokenSource sending,
        CancellationToken ct)
    {
        try
        {
            return await FrameCodec.ReadAsync(stream, ct).ConfigureAwait(false);
        }
        finally
        {
            await sending.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async Task SendEntriesAsync(
        Stream stream,
        Guid transferId,
        ITransferSource source,
        Action<long> onBytesSent,
        Action<int> onEntryCompleted,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            var index = 0;

            await foreach (var entry in source.EnumerateAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();

                if (entry.IsDirectory)
                {
                    await FrameCodec.WriteAsync(stream, new TransferEntryFrame
                    {
                        Index = index,
                        RelativePath = entry.RelativePath,
                        Size = 0,
                        IsDirectory = true,
                    }, ct).ConfigureAwait(false);
                }
                else
                {
                    await SendFileAsync(stream, entry, index, buffer, onBytesSent, ct).ConfigureAwait(false);
                }

                index++;
                onEntryCompleted(index);
            }

            await FrameCodec.WriteAsync(stream, new TransferEndFrame { TransferId = transferId }, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task SendFileAsync(
        Stream stream,
        SourceEntry entry,
        int index,
        byte[] buffer,
        Action<long> onBytesSent,
        CancellationToken ct)
    {
        if (entry.Open is null)
            throw new InvalidOperationException($"нечем открыть {entry.RelativePath}");

        await using var content = await entry.Open(ct).ConfigureAwait(false);

        // Размер берём у уже открытого файла: между обходом дерева и отправкой
        // он мог измениться, и заявленная длина должна совпадать с тем, что реально уйдёт.
        var size = content.CanSeek ? content.Length : entry.Size;

        await FrameCodec.WriteAsync(stream, new TransferEntryFrame
        {
            Index = index,
            RelativePath = entry.RelativePath,
            Size = size,
            IsDirectory = false,
        }, ct).ConfigureAwait(false);

        var remaining = size;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(buffer.Length, remaining);
            var read = await content.ReadAsync(buffer.AsMemory(0, chunk), ct).ConfigureAwait(false);

            if (read == 0)
            {
                // Файл укоротился под нами. Дописать нулями нельзя: получатель прочтёт
                // следующий заголовок из середины данных и тихо испортит всё остальное.
                throw new IOException($"{entry.RelativePath} короче заявленного на {remaining} Б");
            }

            await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
            onBytesSent(read);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task ReadDecisionAsync(Stream stream, Guid transferId, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(DecisionTimeout);

        WireFrame? frame;
        try
        {
            frame = await FrameCodec.ReadAsync(stream, patience.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("получатель не ответил на предложение");
        }

        switch (frame)
        {
            case TransferDecisionFrame decision when decision.TransferId != transferId:
                throw new ProtocolException("решение относится к чужой передаче");

            case TransferDecisionFrame { Accepted: true }:
                return;

            case TransferDecisionFrame declined:
                throw new TransferDeclinedException(declined.Reason);

            case ErrorFrame error:
                throw new ProtocolException($"получатель отказал: {error.Reason}");

            case null:
                throw new ProtocolException("получатель закрыл соединение, не ответив");

            default:
                throw new ProtocolException($"вместо решения пришёл {frame.GetType().Name}");
        }
    }
}
