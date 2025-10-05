using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Platform;

namespace Amethyst.Models;

public class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;

    protected string GetAssemblyResource(string name)
    {
        using (var stream = AssetLoader.Open(new Uri(name)))
        using (StreamReader reader = new StreamReader(stream))
        {
            return reader.ReadToEnd();
        }
    }

    protected bool RaiseAndSetIfChanged<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }

        return false;
    }

    protected void RaisePropertyChanged(string propName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}

public class MainPageViewModelBase : ViewModelBase
{
    private string _iconKey;
    public string Tag { get; set; }
    
    public string NavHeader { get; set; }

    public string IconKey
    {
        get => string.IsNullOrEmpty(_iconKey) ? IconKey : _iconKey;
        set => _iconKey = value;
    }

    public string IconFilledKey { get; set; }

    public bool ShowsInFooter { get; set; }
}
