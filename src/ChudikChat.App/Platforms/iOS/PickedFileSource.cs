using System.Runtime.CompilerServices;
using ChudikChat.Core.Transfer;
using Foundation;
using UniformTypeIdentifiers;

namespace ChudikChat.App.Platforms.iOS;

/// <summary>
/// Файл, выбранный на iPhone: из «Файлов» или из «Фото».
/// </summary>
/// <remarks>
/// Пути, по которому его можно открыть когда угодно, нет ни там, ни там. Файл из «Файлов»
/// лежит вне песочницы Чудика, и доступ к нему держит открытый поток. А «Фото» выгружает
/// снимок во временный файл и удаляет его, как только его показали.
///
/// Поэтому, как и <c>SharedContentSource</c> на Android, источник открывает файл один раз —
/// когда передачу предлагают — и держит открытым до отправки.
/// </remarks>
public sealed class PickedFileSource : ITransferSource, IDisposable
{
    /// <summary>
    /// «Живое фото» — снимок вместе с роликом, одним пакетом. Рядом с ним «Фото» предлагает
    /// и обычный снимок, его и берём: пакет понимают только устройства Apple.
    /// </summary>
    private const string LivePhoto = "com.apple.live-photo";

    private readonly Func<CancellationToken, Task<Stream>> _open;
    private Stream? _content;
    private long _size;

    private PickedFileSource(string? name, Func<CancellationToken, Task<Stream>> open)
    {
        RootName = PathSanitizer.ToSafeFileName(name);
        _open = open;
    }

    public string RootName { get; }

    public bool IsDirectory => false;

    /// <remarks>
    /// Имя — из пути. <see cref="FileBase.FileName"/> здесь — имя для показа, и расширения
    /// в нём может не быть: «Файлы» его прячут.
    /// </remarks>
    public static PickedFileSource FromFiles(FileResult file) =>
        new(Path.GetFileName(file.FullPath), _ => file.OpenReadAsync());

    public static PickedFileSource FromPhotos(NSItemProvider item)
    {
        var type = item.RegisteredTypeIdentifiers
            .FirstOrDefault(x => !x.StartsWith(LivePhoto, StringComparison.Ordinal));

        return new PickedFileSource(PhotoName(item.SuggestedName, type), ct => ExportAsync(item, type, ct));
    }

    public Task<TransferSummary> ScanAsync(CancellationToken ct) => Task.Run(async () =>
    {
        _content = await _open(ct).ConfigureAwait(false);
        _size = _content.Length;

        return new TransferSummary(1, 1, _size);
    }, ct);

    public async IAsyncEnumerable<SourceEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new SourceEntry
        {
            RelativePath = RootName,
            IsDirectory = false,
            Size = _size,
            Open = _ => ValueTask.FromResult(
                Interlocked.Exchange(ref _content, null)
                ?? throw new InvalidOperationException($"{RootName} уже отправлен или не открыт")),
        };

        await Task.CompletedTask;
    }

    /// <summary>Закрывает файл, если до отправки дело не дошло: собеседник отказался или ушёл.</summary>
    public void Dispose() => Interlocked.Exchange(ref _content, null)?.Dispose();

    /// <summary>
    /// Просит «Фото» выгрузить снимок или видео и открывает выгруженное.
    /// </summary>
    /// <remarks>
    /// Временный файл iOS удаляет сразу после обратного вызова, но открытому потоку это
    /// не мешает: содержимое живёт, пока он не закрыт. Поэтому своей копии не делаем —
    /// у видео на несколько гигабайт она заняла бы ещё столько же места.
    ///
    /// Если снимок лежит только в iCloud, выгрузка его сначала скачает и может затянуться.
    /// </remarks>
    private static async Task<Stream> ExportAsync(NSItemProvider item, string? type, CancellationToken ct)
    {
        if (type is null)
            throw new IOException("«Фото» не отдаёт файл");

        var exported = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var progress = item.LoadFileRepresentation(type, (url, error) =>
        {
            try
            {
                if (error is not null)
                    throw new NSErrorException(error);

                var content = new FileStream(
                    url?.Path ?? throw new IOException("«Фото» не отдало файл"),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 0);

                // Передачу успели отменить, и поток уже никому не нужен.
                if (!exported.TrySetResult(content))
                    content.Dispose();
            }
            catch (Exception e)
            {
                exported.TrySetException(e);
            }
        });

        await using var cancelled = ct.Register(() =>
        {
            progress.Cancel();
            exported.TrySetCanceled(ct);
        });

        return await exported.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Имя снимка вместе с расширением: «Фото» называет его без расширения, а по нему
    /// получатель узнаёт, чем файл открыть.
    /// </summary>
    private static string PhotoName(string? suggested, string? type)
    {
        var name = string.IsNullOrWhiteSpace(suggested) ? "Из Фото" : suggested;

        var extension = type is null ? null : UTType.CreateFromIdentifier(type)?.PreferredFilenameExtension;
        if (string.IsNullOrEmpty(extension))
            return name;

        // Сравниваем типы, а не строки: IMG_0001.JPG — это уже public.jpeg, и «.jpeg» ему не нужен.
        var present = Path.GetExtension(name).TrimStart('.');
        var complete = present.Length > 0 && UTType.CreateFromExtension(present)?.Identifier == type;

        return complete ? name : $"{name}.{extension}";
    }
}
