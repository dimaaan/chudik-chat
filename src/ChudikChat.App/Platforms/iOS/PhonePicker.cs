using ChudikChat.Core.Transfer;
using Foundation;
using PhotosUI;
using UIKit;

namespace ChudikChat.App.Platforms.iOS;

/// <summary>
/// Выбор того, что отправить с iPhone: снимки и видео из «Фото» или файлы из «Файлов».
/// </summary>
/// <remarks>
/// Одним окном не обойтись: снимки на iPhone лежат в «Фото», и в «Файлах» их нет.
///
/// «Фото» открываем сами, а не через <see cref="MediaPicker"/>. Тот выбирает снимки и видео
/// порознь, а видео просит в «совместимом» виде — то есть iOS перекодирует его перед отправкой.
/// Чудик передаёт файлы как есть.
///
/// Доступа к медиатеке не просим, он и не нужен: окно выбора рисует сама iOS и отдаёт
/// приложению только то, что человек отметил.
/// </remarks>
public static class PhonePicker
{
    private const string Photos = "Фото и видео";
    private const string Files = "Файлы";

    /// <summary>Пусто, если человек передумал.</summary>
    public static async Task<IReadOnlyList<ITransferSource>> PickAsync() =>
        await Shell.Current.DisplayActionSheetAsync("Что отправить?", "Отмена", null, Photos, Files) switch
        {
            Photos => await PickPhotosAsync(),
            Files => await PickFilesAsync(),
            _ => [],
        };

    private static async Task<IReadOnlyList<ITransferSource>> PickFilesAsync()
    {
        var picked = await FilePicker.Default.PickMultipleAsync();
        return picked?.OfType<FileResult>().Select(PickedFileSource.FromFiles).ToArray() ?? [];
    }

    private static async Task<IReadOnlyList<ITransferSource>> PickPhotosAsync()
    {
        var screen = Platform.GetCurrentUIViewController()
            ?? throw new InvalidOperationException("нет экрана, на котором показать выбор");

        var chosen = new TaskCompletionSource<PHPickerResult[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var configuration = new PHPickerConfiguration
        {
            // Ноль — сколько угодно.
            SelectionLimit = 0,
            PreferredAssetRepresentationMode = PHPickerConfigurationAssetRepresentationMode.Current,
        };

        using var picker = new PHPickerViewController(configuration) { Delegate = new Choice(chosen) };

        // Окно, смахнутое вниз, о выборе может и не сообщить.
        if (picker.PresentationController is { } presentation)
            presentation.Delegate = new Dismissal(chosen);

        await screen.PresentViewControllerAsync(picker, animated: true);

        return (await chosen.Task).Select(x => PickedFileSource.FromPhotos(x.ItemProvider)).ToArray();
    }

    private sealed class Choice(TaskCompletionSource<PHPickerResult[]> chosen) : PHPickerViewControllerDelegate
    {
        public override void DidFinishPicking(PHPickerViewController picker, PHPickerResult[] results)
        {
            picker.DismissViewController(true, null);
            chosen.TrySetResult(results);
        }
    }

    private sealed class Dismissal(TaskCompletionSource<PHPickerResult[]> chosen) : UIAdaptivePresentationControllerDelegate
    {
        public override void DidDismiss(UIPresentationController presentationController) => chosen.TrySetResult([]);
    }
}
