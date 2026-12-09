using System.Windows.Markup;
using Afterstate.Core;

namespace Afterstate.App;

/// <summary>Testo tradotto nello XAML: {local:T 'Salva'}. Cambiando lingua le pagine si ricreano.</summary>
public sealed class T(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider services) => L.T(text);
}
