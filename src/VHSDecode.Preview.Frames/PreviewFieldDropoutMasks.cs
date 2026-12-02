using VHSDecode.Core.Decode;

namespace VHSDecode.Preview;

internal static class PreviewFieldDropoutMasks
{
    internal static (bool[] Luma, bool[] Chroma) Build(PreviewFieldGeometry geometry, TbcDropoutMap? dropouts)
    {
        var luma = new bool[checked(geometry.Width * geometry.HalfHeight)];
        if (dropouts is { Count: > 0 })
        {
            for (int dropout = 0; dropout < dropouts.Count; dropout++)
            {
                int sourceLine = dropouts.FieldLine[dropout];
                int destinationY = sourceLine - geometry.SourceFirstLine;
                if ((uint)destinationY >= (uint)geometry.HalfHeight
                    || geometry.SourceLines[destinationY] != sourceLine)
                {
                    continue;
                }

                int startX = dropouts.StartX[dropout];
                int endX = dropouts.EndX[dropout];
                int destinationOffset = destinationY * geometry.Width;
                for (int x = 0; x < geometry.Width; x++)
                {
                    int sourceX = geometry.SourceColumns[x];
                    if (sourceX >= startX && sourceX < endX)
                    {
                        luma[destinationOffset + x] = true;
                    }
                }
            }
        }

        var chroma = new bool[checked(geometry.ChromaWidth * geometry.ChromaHeight)];
        for (int y = 0; y < geometry.ChromaHeight; y++)
        {
            int lumaY0 = y * 2;
            int lumaY1 = Math.Min(geometry.HalfHeight - 1, lumaY0 + 1);
            for (int x = 0; x < geometry.ChromaWidth; x++)
            {
                int lumaX0 = x * 2;
                int lumaX1 = Math.Min(geometry.Width - 1, lumaX0 + 1);
                chroma[(y * geometry.ChromaWidth) + x] =
                    luma[(lumaY0 * geometry.Width) + lumaX0]
                    || luma[(lumaY0 * geometry.Width) + lumaX1]
                    || luma[(lumaY1 * geometry.Width) + lumaX0]
                    || luma[(lumaY1 * geometry.Width) + lumaX1];
            }
        }

        return (luma, chroma);
    }
}
