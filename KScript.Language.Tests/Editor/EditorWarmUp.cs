using KScript.Language.Analysis;
using KScript.Language.Features;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// Runs the editor once over a sample before a class of editor sweeps starts, so the first test of the class isn't
    /// the one that pays for loading and compiling the analyzer. A class fixture's time isn't counted in any test's.
    /// </summary>
    public sealed class EditorWarmUp
    {
        public EditorWarmUp()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "samples", "scripts", "tour.kscript");
            string text = File.ReadAllText(path);
            var service = new LanguageService(files: SnapshotFiles.Shared);
            DocumentAnalysis analysis = service.Analyze(text, path);
            for (int offset = 0; offset <= text.Length; offset += 13)
            {
                service.GetCompletions(analysis, offset);
                service.GetHover(analysis, offset);
                service.GetSignatureHelp(analysis, offset);
            }
        }
    }
}
