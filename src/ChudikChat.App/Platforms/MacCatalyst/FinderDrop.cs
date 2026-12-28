using Foundation;
using ObjCRuntime;
using UIKit;

namespace ChudikChat.App.Platforms.MacCatalyst;

/// <summary>
/// Принимает файлы и папки, которые перетащили в окно из Finder.
/// </summary>
/// <remarks>
/// Адреса public.file-url, как в «Поделиться», здесь нет: система отдаёт содержимое под его
/// собственным типом. Зато содержимое можно попросить «на месте», и тогда приходит путь
/// к самому файлу, а не к копии. Песочницы у Чудика нет, и читать по этому пути можно
/// и после того, как перетаскивание закончилось.
/// </remarks>
public static class FinderDrop
{
    /// <param name="onDropped">Получает пути. Пусто, если файла на диске за перетащенным нет.</param>
    public static void Attach(UIView view, Action<IReadOnlyList<string>> onDropped)
    {
        // Loaded у страницы срабатывает и при возврате из «О программе»,
        // а два приёмника отправили бы каждый файл дважды.
        if (DropInteractions(view).OfType<FileInteraction>().Any())
            return;

        view.AddInteraction(new FileInteraction(new FileReceiver(onDropped)));
    }

    /// <summary>
    /// То же для поля ввода. У него свой приём перетаскивания, до страницы оно не доходит,
    /// и содержимое текстового файла поле вставило бы в черновик.
    /// </summary>
    public static void AttachToText(UITextView view, Action<IReadOnlyList<string>> onDropped) =>
        view.TextDropDelegate = new TextReceiver(onDropped);

    /// <summary>
    /// Отучает список забирать перетащенное себе, чтобы оно досталось странице.
    /// </summary>
    /// <remarks>
    /// UICollectionView приходит со своим UIDropInteraction. Без делегата он ничего
    /// не принимает, но и дальше не пропускает: над списком файлы некуда было бы отпустить.
    /// Нужен он только для перестановки строк, а её в Чудике нет.
    /// </remarks>
    public static void LetThrough(UIView view)
    {
        if (view is UICollectionView)
        {
            foreach (var own in DropInteractions(view))
                view.RemoveInteraction(own);

            return;
        }

        // Сам список MAUI кладёт внутрь ещё одного вида.
        foreach (var child in view.Subviews)
            LetThrough(child);
    }

    // Interactions отдаёт системные приёмники в обёртке интерфейса, и OfType их не узнаёт.
    // Настоящий тип виден только у самого объекта.
    private static UIDropInteraction[] DropInteractions(UIView view) =>
        view.Interactions
            .Select(x => Runtime.GetNSObject(x.Handle))
            .OfType<UIDropInteraction>()
            .ToArray();

    /// <summary>
    /// Похоже ли перетащенное на файлы. Наверняка это выясняется, только когда их отпустят.
    /// </summary>
    /// <remarks>
    /// Выделенный текст и ссылки узнаются по типам, которых у файлов не бывает: у «.txt»
    /// тип — public.plain-text. А картинку со страницы от файла с картинкой заранее не отличить:
    /// список NSItemProviderFileOptions.OpenInPlace на macOS пуст и для настоящих файлов.
    /// </remarks>
    private static bool LooksLikeFiles(IUIDropSession session) =>
        session.Items.Length > 0 && session.Items.All(item =>
            item.ItemProvider.RegisteredTypeIdentifiers is { Length: > 0 } types
            && !types.Any(type => type is "public.utf8-plain-text" or "public.utf16-external-plain-text" or "public.url"));

    private static async void Take(IUIDropSession session, Action<IReadOnlyList<string>> onDropped)
    {
        try
        {
            // Все запросы — до первого await: позже система содержимое уже не отдаст.
            var found = await Task.WhenAll(session.Items.Select(PathOfAsync).ToArray());
            onDropped(found.OfType<string>().ToArray());
        }
        catch (Exception)
        {
            // Перетаскивание не должно ронять приложение; файл можно выбрать и кнопкой.
        }
    }

    private static Task<string?> PathOfAsync(UIDragItem item)
    {
        var path = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Первый тип — тип самого файла. Следом Finder добавляет com.apple.finder.node,
        // и под ним отдаёт уже копию. Копия не годится: временная, она исчезнет сразу
        // после этого вызова, и отправлять будет нечего.
        item.ItemProvider.LoadInPlaceFileRepresentation(
            item.ItemProvider.RegisteredTypeIdentifiers[0],
            (url, isInPlace, _) => path.TrySetResult(isInPlace ? url?.Path : null));

        return path.Task;
    }

    private sealed class FileInteraction(FileReceiver receiver) : UIDropInteraction(receiver)
    {
        // UIKit держит делегата слабой ссылкой: без этого поля его убрал бы сборщик мусора.
        private readonly FileReceiver _receiver = receiver;
    }

    private sealed class FileReceiver(Action<IReadOnlyList<string>> onDropped) : UIDropInteractionDelegate
    {
        public override bool CanHandleSession(UIDropInteraction interaction, IUIDropSession session) =>
            LooksLikeFiles(session);

        // Без этого ответа UIKit считает, что перетащенное здесь не нужно.
        public override UIDropProposal SessionDidUpdate(UIDropInteraction interaction, IUIDropSession session) =>
            new(UIDropOperation.Copy);

        public override void PerformDrop(UIDropInteraction interaction, IUIDropSession session) =>
            Take(session, onDropped);
    }

    private sealed class TextReceiver(Action<IReadOnlyList<string>> onDropped) : UITextDropDelegate
    {
        // Performer = Delegate: поле само ничего не вставляет, всё сделает WillPerformDrop.
        public override UITextDropProposal GetProposalForDrop(IUITextDroppable textDroppableView, IUITextDropRequest drop) =>
            LooksLikeFiles(drop.DropSession)
                ? new UITextDropProposal(UIDropOperation.Copy) { DropPerformer = UITextDropPerformer.Delegate }
                : drop.SuggestedProposal;

        public override void WillPerformDrop(IUITextDroppable textDroppableView, IUITextDropRequest drop)
        {
            if (LooksLikeFiles(drop.DropSession))
                Take(drop.DropSession, onDropped);
        }
    }
}
