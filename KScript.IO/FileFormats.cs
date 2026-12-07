using System.Text;

using KScript.Metadata;
using KScript.Runtime;

namespace KScript.IO
{
    internal static class FileFormats
    {
        internal static void Register(KScriptPackage.PackageBuilder p)
        {
            p.Command("with_temp_file", "use: fn", "Calls a function with a temporary file, then removes the file when the call ends.", KType.Any,
                c => WithTemporary(c, file: true));
            p.Command("with_temp_folder", "use: fn", "Calls a function with a temporary folder, then removes it when the call ends.", KType.Any,
                c => WithTemporary(c, file: false));
            p.Examples(
                ("@with_temp_file", "<echo>{ @with_temp_file(fn(file) => @exists($file)) }</echo>"),
                ("@with_temp_folder", "<echo>{ @with_temp_folder(fn(folder) => @exists($folder)) }</echo>"));
        }

        private static object WithTemporary(CallContext call, bool file)
        {
            call.Host.CheckWrite($"@{call.Name}()");
            ICallable use = call.Fn(0);
            string folder = Path.Combine(call.Host.FileRoot ?? Path.GetTempPath(), "kscript-" + Guid.NewGuid().ToString("N"));
            call.Host.CheckPath(folder);
            Directory.CreateDirectory(folder);
            try
            {
                string path = file ? Path.Combine(folder, "file") : folder;
                if (file) File.Create(path).Dispose();
                return call.Call(use, new FileValue(path));
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
        }

    }
}
