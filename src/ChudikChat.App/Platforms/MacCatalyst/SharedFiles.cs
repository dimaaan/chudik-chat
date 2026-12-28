using ChudikChat.App.Services;
using ChudikChat.App.ViewModels;
using ChudikChat.Core.Transfer;
using Foundation;
using UIKit;

namespace ChudikChat.App.Platforms.MacCatalyst;

/// <summary>
/// Файлы, которые macOS попросила открыть Чудиком: из «Поделиться» их так передаёт
/// расширение из папки ShareExtension.
/// </summary>
/// <remarks>
/// Приходят настоящие пути, а не копии: песочницы у Чудика нет, и файл читается там,
/// где лежит.
/// </remarks>
public static class SharedFiles
{
    /// <returns>false, если файлов среди адресов нет.</returns>
    public static bool Take(IEnumerable<UIOpenUrlContext> contexts)
    {
        var files = new List<ITransferSource>();

        foreach (var context in contexts)
        {
            if (context.Url is not { IsFileUrl: true, Path: { } path })
                continue;

            try
            {
                files.Add(FileSystemTransferSource.For(path));
            }
            catch (IOException)
            {
                // Файл успели убрать, пока Чудик запускался. Остальные ни при чём.
            }
        }

        if (files.Count == 0)
            return false;

        IPlatformApplication.Current?.Services.GetService<MainViewModel>()?
            .AcceptShare(new IncomingShare(files, Text: null));

        // Вопрос «кому отправить» — на главной, а открыта могла быть «О программе».
        _ = AppShell.ShowMainPageAsync();
        return true;
    }
}
