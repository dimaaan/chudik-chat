namespace ChudikChat.App;

public partial class AppShell : Shell
{
    /// <summary>
    /// Страница подставляется здесь, а не через <c>ContentTemplate</c> в XAML:
    /// шаблон создаёт её сам и мимо контейнера, а странице нужна модель представления.
    /// </summary>
    public AppShell(MainPage page)
    {
        InitializeComponent();

        Items.Add(new ShellContent
        {
            Title = "Чудик",
            Route = "MainPage",
            Content = page,
        });

        // «О программе» — маршрут, а не второй ShellContent: это не раздел приложения,
        // а страница, с которой возвращаются. Возврат даёт стек навигации, и вместе
        // с ним даром достаются аппаратная «Назад» на Android и жест возврата.
        // Страницу по маршруту создаёт контейнер, как и всё остальное здесь.
        Routing.RegisterRoute("about", typeof(AboutPage));
    }

    /// <summary>
    /// Снимает страницы поверх главной — сейчас это «О программе».
    /// </summary>
    /// <remarks>
    /// Нужно, когда на главной появляется то, что человек должен увидеть сразу: переписка
    /// после «Принять» или вопрос, кому отправить то, чем поделились.
    /// </remarks>
    public static async Task ShowMainPageAsync()
    {
        try
        {
            if (Current is { Navigation.NavigationStack.Count: > 1 } shell)
                await shell.Navigation.PopToRootAsync(animated: false);
        }
        catch (Exception)
        {
            // Не вышло — «Назад» вернёт на главную и так.
        }
    }
}
