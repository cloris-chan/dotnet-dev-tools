using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;

namespace CSharpTools;

internal static class Manifest
{
    // Map PE resources as data only. Do not run the target to discover its manifest.
    public static string ExecutionLevel(string file)
    {
        const uint AsDataFile = 0x2, AsImageResource = 0x20;
        const int ManifestResource = 24, ProcessManifest = 1;
        var handle = LoadLibraryExW(Path.GetFullPath(file), 0, AsDataFile | AsImageResource);
        if (handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var info = FindResourceW(handle, ProcessManifest, ManifestResource);
            if (info == 0) return "unspecified";
            var size = SizeofResource(handle, info);
            if (size == 0 || size > 1024 * 1024) throw new InvalidDataException("Invalid manifest size.");
            var data = LockResource(LoadResource(handle, info));
            if (data == 0) throw new InvalidDataException("Could not read the embedded manifest.");
            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024
            });
            return XDocument.Load(reader).Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "requestedExecutionLevel")?
                .Attribute("level")?.Value ?? "unspecified";
        }
        finally { FreeLibrary(handle); }
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    private static extern nint LoadLibraryExW(string file, nint reserved, uint flags);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern nint FindResourceW(nint module, nint name, nint type);
    [DllImport("kernel32.dll")] private static extern uint SizeofResource(nint module, nint info);
    [DllImport("kernel32.dll")] private static extern nint LoadResource(nint module, nint info);
    [DllImport("kernel32.dll")] private static extern nint LockResource(nint resource);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(nint module);
}
