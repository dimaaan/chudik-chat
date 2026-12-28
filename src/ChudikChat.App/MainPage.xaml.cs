using System.Collections.Specialized;
using System.ComponentModel;
using ChudikChat.App.Services;
using ChudikChat.App.ViewModels;
using CommunityToolkit.Maui.Core;

namespace ChudikChat.App;

public partial class MainPage : ContentPage
{
    /// <summary>Ширина, ниже которой список и переписка перестают помещаться рядом.</summary>
    private const double WideThreshold = 700;

    /// <summary>Куда ставить последнее сообщение, прокручивая к нему.</summary>
    /// <remarks>
    /// К нижнему краю, то есть End, — везде, кроме Windows. Там MAUI делает End в два
    /// шага: ScrollIntoView ставит сообщение к верхнему краю, а затем список сдвигается
    /// вверх на высоту видимой части без высоты сообщения — чтобы оно оказалось внизу.
    /// Но последнее сообщение к верхнему краю не встаёт: список упирается в конец,
    /// и оно уже внизу. Второй шаг уводил его за нижний край, и вместо конца переписки
    /// показывалось то, что на экран выше, — где-то её середина.
    ///
    /// MakeVisible — один ScrollIntoView с наименьшей прокруткой: сообщение ниже
    /// видимой части встаёт к нижнему краю, а уже видимое остаётся на месте.
    /// Сообщение выше видимой части при этом встаёт к верхнему краю, и его видно
    /// с начала — так же, как на Android: End там доводит до нижнего края видимую
    /// часть сообщения, а у сообщения выше экрана она и так у края.
    /// </remarks>
#if WINDOWS
    private const ScrollToPosition LastMessagePosition = ScrollToPosition.MakeVisible;
#else
    private const ScrollToPosition LastMessagePosition = ScrollToPosition.End;
#endif

    private readonly MainViewModel _model;
    private INotifyCollectionChanged? _watchedMessages;
    private bool _isWide = true;
    private bool _started;

    public MainPage(MainViewModel model)
    {
        InitializeComponent();

        _model = model;
        BindingContext = model;
        model.PropertyChanged += OnModelPropertyChanged;

        WatchListSize();

        // Нативный обработчик доступен только после того, как создан платформенный вид.
        Loaded += (_, _) => FileDrop.Attach(this, OnFilesDropped);

        foreach (var list in new[] { PeersView, MessagesView, TransfersView })
            list.Loaded += (_, _) => FileDrop.LetThrough(list);

        // По появлению нативного вида у самого поля: вид создаётся один раз,
        // и подписка на Enter не задвоится, как бы ни ходили по страницам.
        DraftEditor.HandlerChanged += (_, _) =>
        {
            SendOnEnter.Attach(DraftEditor, model.SendCommand);
            FileDrop.AttachToEditor(DraftEditor, OnFilesDropped);
        };
    }

    private void OnFilesDropped(IReadOnlyList<string> paths)
    {
        if (_model.SelectedPeer is not { } peer)
        {
            _model.Status = "сначала выберите, кому отправить";
            return;
        }

        // Например, картинка прямо со страницы в браузере.
        if (paths.Count == 0)
        {
            _model.Status = "это не файл с диска — сначала сохраните его";
            return;
        }

        // Передачи идут по отдельным соединениям, поэтому запускаем их разом.
        foreach (var path in paths)
            _ = _model.SendPathAsync(peer, path, Directory.Exists(path));
    }

    /// <summary>
    /// Долгое нажатие по пузырьку — копирование текста сообщения.
    /// </summary>
    /// <remarks>
    /// Обработчик, а не команда в разметке, потому что поведение в MAUI наследуется
    /// от BindableObject, а не от Element: собственного BindingContext у него нет,
    /// {Binding .} обратилось бы в null, а {Binding Source={RelativeSource ...}}
    /// бросает InvalidOperationException прямо при разборе разметки. Зато отправителем
    /// события приходит сам элемент, к которому поведение прицеплено, — а у него
    /// BindingContext как раз нужное сообщение.
    /// </remarks>
    private void OnMessageLongPressed(object? sender, LongPressCompletedEventArgs e)
    {
        if (sender is BindableObject { BindingContext: MessageViewModel message })
            _model.CopyTextCommand.Execute(message);
    }

    /// <summary>
    /// Аппаратная «Назад» на главной странице уводит Чудика в фон, а не закрывает его.
    /// </summary>
    /// <remarks>
    /// Так поступает и сам Android 12+, но только с задачей, начатой с домашнего экрана.
    /// Чудика, которого запустило «Поделиться», задача начинается с чужого интента, и такую
    /// система закрывает. Уничтожение окна гасит движок, и передача, ждущая «Принять»
    /// на той стороне, умирала бы ровно тогда, когда человек возвращается туда, откуда
    /// поделился. На Android 8–11 так закрывался любой Чудик.
    ///
    /// Сюда «Назад» доходит, только когда поверх главной ничего нет: Shell сначала спрашивает
    /// видимую страницу и лишь потом снимает её со стека, так что «О программе» закрывается
    /// по-прежнему. Завершить Чудика на Android — смахнуть его из «Недавних».
    /// </remarks>
    protected override bool OnBackButtonPressed()
    {
#if ANDROID
        if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is { } activity)
        {
            activity.MoveTaskToBack(true);
            return true;
        }
#endif
        return base.OnBackButtonPressed();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (_started)
            return;

        _started = true;

        try
        {
            await _model.InitializeAsync();
        }
        catch (Exception e)
        {
            await DisplayAlertAsync("Не удалось запуститься", e.Message, "Ладно");
        }
    }

    /// <summary>
    /// Раскладка решается здесь, а не в XAML: правило простое и зависит сразу
    /// от ширины окна и от того, выбран ли собеседник.
    /// </summary>
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);

        var wide = width >= WideThreshold;
        if (wide == _isWide && width > 0)
        {
            ApplyLayout();
            return;
        }

        _isWide = wide;
        ApplyLayout();
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.SelectedPeer))
            return;

        ApplyLayout();
        WatchMessages();
        ScrollToOpenedChat();
    }

    private void ApplyLayout()
    {
        var hasPeer = _model.SelectedPeer is not null;

        if (_isWide)
        {
            PeersColumn.Width = new GridLength(300);
            ChatColumn.Width = GridLength.Star;
            PeersPane.IsVisible = true;
            ChatPane.IsVisible = true;
        }
        else if (hasPeer)
        {
            PeersColumn.Width = new GridLength(0);
            ChatColumn.Width = GridLength.Star;
            PeersPane.IsVisible = false;
            ChatPane.IsVisible = true;
        }
        else
        {
            PeersColumn.Width = GridLength.Star;
            ChatColumn.Width = new GridLength(0);
            PeersPane.IsVisible = true;
            ChatPane.IsVisible = false;
        }

        // Узкая раскладка с открытой перепиской — единственное состояние, где список
        // остался за кадром. Своё имя в шапке читается там как переписка с самим
        // собой, а имя собеседника взять больше неоткуда: своей шапки у переписки нет.
        //
        // Кнопки уходят вместе со списком. «Обновить» опрашивает сеть ради него же,
        // а «Имя» переименовывает себя — и рядом с чужим именем читается ровно
        // наоборот. «?» про приложение, то есть тоже про эту сторону, и вдобавок
        // в узкой шапке рядом с чужим именем и адресом ему просто нет места.
        // Все три возвращаются кнопкой «‹ Список».
        var aboutPeer = !_isWide && hasPeer;

        MyIdentity.IsVisible = !aboutPeer;
        PeerIdentity.IsVisible = aboutPeer;
        BackButton.IsVisible = aboutPeer;
        RenameButton.IsVisible = !aboutPeer;
        RefreshButton.IsVisible = !aboutPeer;
        AboutAppButton.IsVisible = !aboutPeer;
    }

    private void WatchMessages()
    {
        if (_watchedMessages is not null)
            _watchedMessages.CollectionChanged -= OnMessagesChanged;

        _watchedMessages = _model.SelectedPeer?.Messages;

        if (_watchedMessages is not null)
            _watchedMessages.CollectionChanged += OnMessagesChanged;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
            ScrollToLastMessage();
    }

    /// <summary>Прокручивает переписку к концу, когда меняется размер списка.</summary>
    /// <remarks>
    /// Список при уменьшении держится за верхний край, и последние сообщения уходят вниз
    /// за границу видимой части. Ужимают его клавиатура на телефоне, строки передач,
    /// растущее поле ввода и само окно.
    ///
    /// На Windows — по событию нативного списка. SizeChanged от MAUI приходит посреди
    /// раскладки: у MAUI размер уже новый, а нативный список его ещё не получил. Последнее
    /// сообщение в нём пока на экране, прокручивать MakeVisible нечего, — и тут же список
    /// ужимается. Прокрутка отставала на одну смену размера, и каждая новая строка передачи
    /// прятала под нижний край столько, сколько занимала сама.
    ///
    /// Нативное событие приходит, когда список уже разложен, а кадр ещё не показан. Очередь
    /// диспетчера, как в <see cref="ScrollToOpenedChat"/>, тоже довела бы до конца, но кадром
    /// позже: при каждой новой строке передачи последнее сообщение мигало бы.
    /// </remarks>
    private void WatchListSize()
    {
#if WINDOWS
        // Как и у поля ввода: нативный вид создаётся один раз, и подписка не задвоится.
        MessagesView.HandlerChanged += (_, _) =>
        {
            if (MessagesView.Handler?.PlatformView is Microsoft.UI.Xaml.FrameworkElement list)
                list.SizeChanged += (_, _) => ScrollToLastMessage();
        };
#else
        MessagesView.SizeChanged += (_, _) => ScrollToLastMessage();
#endif
    }

    /// <summary>Прокручивает к концу только что открытую переписку.</summary>
    /// <remarks>
    /// На Windows — не сразу и по разложенному списку. Сразу после смены собеседника
    /// список к прокрутке не готов. Он может быть ещё скрыт: видимым его делает привязка
    /// к HasSelection, а она срабатывает после этого обработчика. И даже видимый, он ещё
    /// не разложил новые сообщения: ScrollIntoView, пришедший до раскладки, ставит
    /// последнее сообщение по ещё не измеренной ячейке, и оно повисает под нижним краем.
    /// Ячейка MAUI, пока в ней нет пузырька, меряется заглушкой в 32 точки, настоящую
    /// высоту сообщения на экране получают позже — и конец уезжал вниз, а переписка
    /// оставалась открытой где-то в середине.
    ///
    /// Из очереди диспетчера прокрутка идёт, когда привязки уже отработали, а UpdateLayout
    /// раскладывает список тут же. По разложенному списку ScrollIntoView ставит последнее
    /// сообщение по его настоящей высоте, и дальше WinUI держит его у нижнего края, пока
    /// остальные получают свою.
    /// </remarks>
    private void ScrollToOpenedChat()
    {
#if WINDOWS
        Dispatcher.Dispatch(() =>
        {
            (MessagesView.Handler?.PlatformView as Microsoft.UI.Xaml.UIElement)?.UpdateLayout();
            ScrollToLastMessage();
        });
#else
        ScrollToLastMessage();
#endif
    }

    private void ScrollToLastMessage()
    {
        var messages = _model.SelectedPeer?.Messages;
        if (messages is null || messages.Count == 0)
            return;

        MessagesView.ScrollTo(messages.Count - 1, position: LastMessagePosition, animate: false);
    }
}
