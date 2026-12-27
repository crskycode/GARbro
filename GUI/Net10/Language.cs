using System;
using System.Configuration;
using System.Globalization;
using System.Linq;
using System.Windows.Controls;
using GARbro.GUI.Properties;

namespace GARbro.GUI.Properties
{
    internal sealed partial class Settings
    {
        [UserScopedSetting, DefaultSettingValue ("")]
        public string UILanguage
        {
            get => (string)this[nameof (UILanguage)];
            set => this[nameof (UILanguage)] = value;
        }
    }
}

namespace GARbro.GUI
{
    public partial class App
    {
        internal static readonly string[] Languages = { "", "en", "zh-Hans", "zh-Hant", "ja-JP", "ko-KR", "ru-RU" };

        // Existing x:Static resources are resolved once when each window is created.
        static void ApplyLanguage ()
        {
            string language = Settings.Default.UILanguage;
            if (!string.IsNullOrEmpty (language) && Languages.Contains (language))
            {
                var culture = CultureInfo.GetCultureInfo (language);
                CultureInfo.DefaultThreadCurrentUICulture = culture;
                CultureInfo.CurrentUICulture = culture;
            }
        }
    }

    public partial class MainWindow
    {
        protected override void OnSourceInitialized (EventArgs e)
        {
            base.OnSourceInitialized (e);
            var menu = MainMenuBar.Children.OfType<Menu>().First (m => m.IsMainMenu);
            var language = new MenuItem { Header = "Language" };
            foreach (var code in GARbro.GUI.App.Languages)
            {
                string label = code switch {
                    "" => "System default",
                    "zh-Hans" => "简体中文（重启生效）",
                    "zh-Hant" => "繁體中文（重新啟動後生效）",
                    "ja-JP" => "日本語（再起動後に適用）",
                    "ko-KR" => "한국어 (다시 시작 후 적용)",
                    "ru-RU" => "Русский (после перезапуска)",
                    _ => "English (after restart)"
                };
                var item = new MenuItem { Header = label, IsCheckable = true,
                                          IsChecked = code == Settings.Default.UILanguage };
                item.Click += (sender, args) => {
                    Settings.Default.UILanguage = code;
                    foreach (MenuItem choice in language.Items)
                        choice.IsChecked = choice == item;
                };
                language.Items.Add (item);
            }
            menu.Items.Add (language);
        }
    }
}
