using System.Runtime.CompilerServices;
using Android.Content;
using Android.Provider;
using Android.Webkit;
using ChudikChat.Core.Transfer;
using Microsoft.Win32.SafeHandles;
using AndroidUri = Android.Net.Uri;

namespace ChudikChat.App.Platforms.Android;

/// <summary>
/// Файл, которым поделились из другого приложения: адрес content:// вместо пути на диске.
/// </summary>
/// <remarks>
/// Содержимое читается прямо из дескриптора, который отдаёт поставщик, без копии.
/// MAUI в таких случаях копирует файл во временную папку — так устроен его FilePicker, —
/// и видео на пару гигабайт сначала целиком переписывалось бы внутри телефона и только
/// потом ехало по сети, да ещё столько же места занимало бы, пока едет.
///
/// Прочитать адрес можно и через несколько минут, когда собеседник наконец нажмёт
/// «Принять»: право на чтение выдано активити, которой доставлен интент, и живёт,
/// пока жива она. Активити у Чудика одна, и живёт она столько же, сколько движок.
/// </remarks>
public sealed class SharedContentSource : ITransferSource, IDisposable
{
    private readonly AndroidUri _uri;
    private readonly long? _declaredSize;
    private FileStream? _content;
    private long _size;

    private SharedContentSource(AndroidUri uri, string rootName, long? declaredSize)
    {
        _uri = uri;
        RootName = rootName;
        _declaredSize = declaredSize;
    }

    public string RootName { get; }

    public bool IsDirectory => false;

    private static ContentResolver Resolver =>
        global::Android.App.Application.Context.ContentResolver
        ?? throw new InvalidOperationException("нет ContentResolver");

    /// <summary>
    /// Спрашивает у поставщика имя и размер.
    /// </summary>
    /// <remarks>
    /// Сам файл здесь не открывается. Зовут отсюда в главном потоке, прямо из доставки
    /// интента, а открытие у облачного поставщика может означать загрузку из сети.
    /// Запрос же — это только описание файла, его отдают сразу.
    /// </remarks>
    public static SharedContentSource From(AndroidUri uri)
    {
        string? name = null;
        long? size = null;

        try
        {
            using var cursor = Resolver.Query(
                uri, [IOpenableColumns.DisplayName, IOpenableColumns.Size], null, null, null);

            if (cursor is not null && cursor.MoveToFirst())
            {
                var nameColumn = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                if (nameColumn >= 0 && !cursor.IsNull(nameColumn))
                    name = cursor.GetString(nameColumn);

                var sizeColumn = cursor.GetColumnIndex(IOpenableColumns.Size);
                if (sizeColumn >= 0 && !cursor.IsNull(sizeColumn))
                    size = cursor.GetLong(sizeColumn);
            }
        }
        catch (Java.Lang.Exception)
        {
            // Отвечать на запрос поставщик не обязан. Имя возьмём из адреса, размер — у дескриптора.
        }

        return new SharedContentSource(uri, NameOf(uri, name), size);
    }

    /// <remarks>
    /// Файл открывается здесь, а не при отправке, и остаётся открытым до неё. Размер нужен
    /// уже в предложении, а заявленный поставщиком бывает пуст, а бывает и неточен — получатель
    /// же обрывает передачу, как только байтов приходит больше обещанного. Дескриптор обычного
    /// файла знает правду. Открывать второй раз незачем: облачный поставщик и скачал бы второй раз.
    ///
    /// В пуле потоков — потому что движок зовёт обход прямо из потока, начавшего отправку,
    /// то есть из главного.
    /// </remarks>
    public Task<TransferSummary> ScanAsync(CancellationToken ct) => Task.Run(() =>
    {
        var descriptor = Resolver.OpenFileDescriptor(_uri, "r")
            ?? throw new FileNotFoundException("приложение не отдало файл", RootName);

        try
        {
            // Минус единица — это канал, а не файл: поставщик пишет содержимое на лету.
            // Тогда остаётся заявленный размер, а без него передачу не предложить вовсе.
            _size = descriptor.StatSize >= 0
                ? descriptor.StatSize
                : _declaredSize ?? throw new IOException("приложение не сообщило размер файла");

            _content = new FileStream(
                new SafeFileHandle(descriptor.DetachFd(), ownsHandle: true),
                FileAccess.Read,
                bufferSize: 0);
        }
        finally
        {
            // После DetachFd закрывать уже нечего, и Close ничего не делает.
            // Без него — то есть при исключении выше — дескриптор утёк бы до сборки мусора.
            descriptor.Close();
            descriptor.Dispose();
        }

        return new TransferSummary(1, 1, _size);
    }, ct);

    public async IAsyncEnumerable<SourceEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new SourceEntry
        {
            RelativePath = RootName,
            IsDirectory = false,
            Size = _size,
            Open = _ => ValueTask.FromResult<Stream>(
                Interlocked.Exchange(ref _content, null)
                ?? throw new InvalidOperationException($"{RootName} уже отправлен или не открыт")),
        };

        await Task.CompletedTask;
    }

    /// <summary>Закрывает файл, если до отправки дело не дошло: собеседник отказался или ушёл.</summary>
    public void Dispose() => Interlocked.Exchange(ref _content, null)?.Dispose();

    /// <remarks>
    /// Имя берётся у поставщика, а нет его — из адреса. У медиатеки там номер записи,
    /// и тогда к нему хотя бы приставляется расширение по типу: без расширения получатель
    /// не узнает, чем файл открыть.
    /// </remarks>
    private static string NameOf(AndroidUri uri, string? displayName)
    {
        var name = PathSanitizer.ToSafeFileName(displayName ?? uri.LastPathSegment);
        if (Path.HasExtension(name))
            return name;

        var type = Resolver.GetType(uri);
        var extension = type is null ? null : MimeTypeMap.Singleton?.GetExtensionFromMimeType(type);

        return string.IsNullOrEmpty(extension) ? name : $"{name}.{extension}";
    }
}
