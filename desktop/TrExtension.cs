using Microsoft.UI.Xaml.Markup;

namespace LTEXP.Desktop;

public sealed class TrExtension : MarkupExtension
{
    public string Key { get; set; } = "";
    protected override object ProvideValue() => Ui.Text(Key);
}
