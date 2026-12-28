using ChudikChat.App.Platforms.MacCatalyst;
using Foundation;
using UIKit;

namespace ChudikChat.App;

// Окно на macOS живёт в сцене UIKit; почему — в Info.plist. Почти всё делает
// MauiUISceneDelegate, как в шаблоне MAUI 11. Имя в Register должно совпадать
// с UISceneDelegateClassName в Info.plist.
[Register("SceneDelegate")]
public class SceneDelegate : MauiUISceneDelegate
{
	// Сюда приходят файлы из «Поделиться», и при закрытом Чудике тоже: macOS сначала
	// создаёт сцену, а файлы отдаёт следом, отдельным вызовом.
	public override bool OpenUrl(UIScene scene, NSSet<UIOpenUrlContext> urlContexts) =>
		SharedFiles.Take(urlContexts) || base.OpenUrl(scene, urlContexts);
}
