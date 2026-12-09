using Afterstate.Core;
using System.Windows;
using System.Windows.Controls;

namespace Afterstate.App;

/// <summary>
/// Negli SDK pubblici di Wooting non risulta una funzione documentata per cambiare profilo, quindi qui non ci
/// sono selettori finti: solo come usare App Linking e l'alternativa con un programma esterno.
/// </summary>
public static class WootingGuide
{
    public const string Url = "https://wooting.io/wootility/changelogs/5.4.0";

    public static void Show(Window owner)
    {
        var w = new Window { Title = L.T("Tastiera Wooting"), Width = 600, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize };
        Ui.Dialog(w, owner);
        var p = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        p.Children.Add(new TextBlock { Text = L.T("Profilo della tastiera Wooting"), Style = Ui.Style("H1"), FontSize = 24 });
        p.Children.Add(Ui.Text(L.T("Afterstate non cambia direttamente il profilo: gli SDK pubblici di Wooting riguardano input analogico e luci, e non risulta una funzione documentata per farlo. La strada ufficiale è App Linking, inclusa in Wootility dalla versione 5.4.0."), top: 8));
        p.Children.Add(Ui.Text(L.T("Attivare App Linking"), "H2", 20));
        p.Children.Add(Ui.Text(L.T("1. In Wootility apri Settings → Background Service e installa Wooting Background Service. Serve il firmware 2.14.0 o successivo.\n2. In Keyboard → My Profiles trascina un profilo in Linked Profiles e collega il gioco. Puoi collegare fino a 8 app per profilo.\n3. Avvia il gioco. Il servizio deve restare attivo, Wootility può essere chiusa."), top: 6));
        p.Children.Add(Ui.Text(L.T("Che cosa lo fa scattare"), "H2", 20));
        p.Children.Add(Ui.Text(L.T("App Linking segue la finestra in primo piano: se passi al browser, la tastiera cambia profilo anche con il gioco aperto. Le sezioni «All'avvio» e «Alla chiusura» di Afterstate seguono invece il processo."), top: 6));
        p.Children.Add(Ui.Text(L.T("Alternativa avanzata"), "H2", 20));
        p.Children.Add(Ui.Text(L.T("Se hai un programma che sa cambiare profilo da riga di comando, aggiungi l'azione «Esegui un programma o uno script» e indica i suoi argomenti. Afterstate controlla solo il codice di uscita, non il profilo della tastiera. Non usarla insieme ad App Linking per la stessa app.\n\nEsiste anche Wooting Profile Switcher di ShayBox, un progetto di terze parti che cambia profilo in base alla finestra attiva. Non è stato provato con Afterstate e richiede Wootility chiusa."), top: 6));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        var web = new Button { Content = L.T("Apri la pagina di Wooting"), Margin = new Thickness(0, 0, 8, 0) };
        web.Click += (_, _) => App.OpenShell(Url);
        buttons.Children.Add(web);
        buttons.Children.Add(new Button { Content = L.T("Chiudi"), IsCancel = true, IsDefault = true, Style = Ui.Style("Primary") });
        p.Children.Add(buttons);
        w.Content = p;
        w.ShowDialog();
    }
}
