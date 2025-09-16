using System.ComponentModel;
using System.Globalization;
using Amethyst.Classes;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using Newtonsoft.Json;

namespace Amethyst.Utils;

public class Translator : INotifyPropertyChanged
{
    public static Translator Get { get; } = new();

    public event PropertyChangedEventHandler PropertyChanged;

    public string String(string key)
    {
        if (!Design.IsDesignMode)
            return Interfacing.LocalizedJsonString(key);

        if (Interfacing.EnglishJsonString(key) == key)
        {
            Interfacing.LoadJsonStringResources("en");
            Interfacing.LoadJsonStringResourcesEnglish();
        }

        return Interfacing.EnglishJsonString(key);
    }

    public string this[string key] => String(key);

    public string Culture => AppData.Settings.AppLanguage;

    public void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}

public class LocalisationFileJson
{
    [JsonProperty("language")] public string Language = string.Empty;
    [JsonProperty("messages")] public List<LocalizedMessage> Messages = [];
}

public class LocalizedMessage
{
    [JsonProperty("translatorComment")] public string Comment = string.Empty;
    [JsonProperty("id")] public string Id = string.Empty;
    [JsonProperty("translation")] public string Translation = string.Empty;
}

public class TranslateExtension : MarkupExtension
{
    public TranslateExtension()
    {
        Key = "";
        Arguments = [];
    }

    public TranslateExtension(string key)
    {
        Key = key;
        Arguments = [];
    }

    public TranslateExtension(string key, IList<IBinding> arguments)
    {
        Key = key;
        Arguments = arguments ?? [];
    }

    public string Key { get; set; }
    public IList<IBinding> Arguments { get; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var multi = new MultiBinding { Converter = new TranslateConverter(Key) };

        multi.Bindings.Add(new Binding { Source = Translator.Get, Path = nameof(Translator.Culture), Mode = BindingMode.OneWay });

        foreach (var arg in Arguments)
            multi.Bindings.Add(arg);

        return multi;
    }
}

public class TranslateConverter(string key) : IMultiValueConverter
{
    public object Convert(IList<object> values, Type targetType, object parameter, CultureInfo culture)
    {
        var args = values.Skip(1).ToArray();
        var raw = Translator.Get.String(key);
        return args.Length > 0 ? raw.Format(args) : raw;
    }
}
