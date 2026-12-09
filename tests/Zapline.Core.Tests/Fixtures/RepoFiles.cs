namespace Zapline.Core.Tests.Fixtures;

/// <summary>Files from the repository checkout (found by walking up to Zapline.slnx), e.g. lib/libmpv.lock.json.</summary>
internal static class RepoFiles
{
    public static string Path(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "Zapline.slnx")))
            {
                return System.IO.Path.Combine(dir.FullName, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
            }
        }

        throw new InvalidOperationException("Zapline.slnx not found above " + AppContext.BaseDirectory);
    }
}
