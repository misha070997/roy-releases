using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Roy.App;

/// <summary>
/// Соглашение при первом запуске. Принятие хранится у пользователя:
/// %LOCALAPPDATA%\Roy\consent.txt (номер версии текста).
/// При изменении текста увеличить Version — окно покажется снова.
/// </summary>
public static class Consent
{
    public const int Version = 1;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roy", "consent.txt");

    public static bool IsAccepted()
    {
        try { return File.Exists(FilePath) && File.ReadAllText(FilePath).Trim() == Version.ToString(); }
        catch { return false; }
    }

    private static void Accept()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, Version.ToString());
    }

    public static async Task<bool> AskAsync(XamlRoot root)
    {
        var text = new StackPanel { Spacing = 10, MaxWidth = 380 };
        void P(string s) => text.Children.Add(new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap });

        P("Roy синхронизирует файлы между вашими устройствами.");
        P("• Файлы передаются только между вашими устройствами — через вашу сеть Tailscale или локальную сеть. " +
          "Разработчику ничего не отправляется: нет телеметрии и своих серверов.");
        P("• Программа бесплатная, для личного использования и предоставляется «как есть», без гарантий.");
        P("• Синхронизация переносит и удаления. Старые версии хранятся 30 дней, но это не замена " +
          "резервному копированию — держите отдельную копию важных файлов.");

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "Добро пожаловать в Roy",
            Content = new ScrollViewer { Content = text },
            PrimaryButtonText = "Принимаю",
            CloseButtonText = "Выйти",
            DefaultButton = ContentDialogButton.Primary,
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return false;
        Accept();
        return true;
    }
}
