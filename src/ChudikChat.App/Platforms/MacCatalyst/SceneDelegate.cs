using Foundation;

namespace ChudikChat.App;

// Окно на macOS живёт в сцене UIKit; почему — в Info.plist. Делегат пустой, всё
// делает MauiUISceneDelegate, ровно как в шаблоне MAUI 11. Имя в Register должно
// совпадать с UISceneDelegateClassName в Info.plist.
[Register("SceneDelegate")]
public class SceneDelegate : MauiUISceneDelegate
{
}
