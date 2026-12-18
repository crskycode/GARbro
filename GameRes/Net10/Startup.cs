using System.Runtime.CompilerServices;
using System.Text;

namespace GameRes
{
    internal static class Startup
    {
        // Encodings.cp932 and plugin fields may be initialized before any host code runs.
        [System.Diagnostics.CodeAnalysis.SuppressMessage ("Usage", "CA2255",
            Justification = "Every host must register the legacy code pages before static fields initialize.")]
        [ModuleInitializer]
        internal static void RegisterCodePages ()
        {
            Encoding.RegisterProvider (CodePagesEncodingProvider.Instance);
        }
    }
}
