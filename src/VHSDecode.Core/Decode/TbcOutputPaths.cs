namespace VHSDecode.Core.Decode;

public sealed record TbcOutputPaths(string TbcPath, string JsonPath, string? ChromaPath = null, string? DbPath = null)
{
    internal static TbcOutputPaths For(DecodeSession session)
    {
        bool oldRawChroma = session.ChromaOptions is { WriteChroma: true, UseOldRawChromaOutput: true };
        return For(session.OutputBase, oldRawChroma);
    }

    internal static TbcOutputPaths For(string outputBase, bool oldRawChroma = false)
    {
        string tbcPath = outputBase + (oldRawChroma ? ".tbcy" : ".tbc");
        string chromaPath = outputBase + (oldRawChroma ? ".tbcc" : "_chroma.tbc");
        return new TbcOutputPaths(tbcPath, outputBase + ".tbc.json", chromaPath, outputBase + ".tbc.db");
    }
}
