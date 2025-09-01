using Avalonia.Controls;

namespace Amethyst.Installer.Controls
{
    public sealed partial class TitleControl : UserControl
    {
        public TitleControl()
        {
            this.InitializeComponent();
            DataContext = this;
        }
    }
}
