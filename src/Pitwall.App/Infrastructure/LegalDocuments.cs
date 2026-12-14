using System.IO;
using System.Windows;

namespace Pitwall.App.Infrastructure;

/// <summary>The privacy policy and third-party notices embedded in the app (legal\*.txt).</summary>
public static class LegalDocuments
{
    public const string Privacy = "PRIVACY.txt";
    public const string ThirdPartyNotices = "THIRD-PARTY-NOTICES.txt";

    public const string IracingDisclaimer =
        "Pitwall is an independent product of Green Delta Systems. It is not affiliated with, endorsed by, or sponsored by " +
        "iRacing.com Motorsport Simulations, LLC. iRacing is a trademark of iRacing.com Motorsport Simulations, LLC.";

    public static string Load(string name)
    {
        var info = Application.GetResourceStream(new Uri($"pack://application:,,,/Legal/{name}"))
                   ?? throw new FileNotFoundException($"Embedded document {name} is missing.");
        using var reader = new StreamReader(info.Stream);
        return reader.ReadToEnd();
    }

    public static string Title(string name) => name switch
    {
        Privacy => "Privacy policy",
        ThirdPartyNotices => "Third-party notices",
        _ => name
    };
}
