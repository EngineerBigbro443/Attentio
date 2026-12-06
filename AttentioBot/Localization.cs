// The app's two languages, in one place.
//
// No .dc.html in this project built out a string table, so there is nothing
// to copy: this covers exactly the UI text Attentio actually shows. Calls
// read Loc.T("English", "Indonesia") inline at the point of use, which keeps
// each translation next to the thing it labels instead of in a resource file
// a reader has to cross-reference.
//
// The Indonesian is the register a lecturer would use with a tool, not a
// literal gloss: "Gabung & mulai pantau", not "Bergabung dan mulai
// pemantauan".
namespace Attentio
{
    internal static class Loc
    {
        /// Set from AppSettings.LanguageIsIndonesian at startup and on save.
        public static bool Indonesian;

        public static string T(string en, string id)
        {
            return Indonesian ? id : en;
        }
    }
}
