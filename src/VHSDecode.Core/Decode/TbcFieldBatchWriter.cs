using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class TbcFieldBatchWriter
{
    internal static TbcFirstFieldDecodeResult WriteFirst(DecodeSession session, TbcDecodedField field)
    {
        TbcOutputPaths paths = TbcOutputPaths.For(session);
        TbcDecodedField[] fields = [field];
        WriteVideoFields(session, paths, fields);
        WriteMetadata(session, paths, fields, fieldOrder: null, fieldIdentities: null);

        return new TbcFirstFieldDecodeResult(true, $"Wrote first TBC field to {paths.TbcPath}", paths, field);
    }

    internal static TbcFieldSequenceDecodeResult Write(
        DecodeSession session,
        IReadOnlyList<TbcDecodedField> fields,
        ILaserDiscEfmOutputWriter efmOutputWriter)
    {
        TbcOutputPaths paths = TbcOutputPaths.For(session);
        var writtenFields = new List<TbcDecodedField>(fields.Count);
        var writtenOrder = new List<TbcFieldOrderDecision>(fields.Count);
        using (var planner = new TbcSequenceWritePlanner(session))
        {
            foreach (TbcDecodedField field in fields)
            {
                foreach (var write in planner.Add(field))
                {
                    writtenFields.Add(write.Field);
                    writtenOrder.Add(write.Decision);
                }
            }
        }

        foreach (TbcDecodedField field in writtenFields)
        {
            if (field.Samples.Length != session.TbcFrameSpec.FieldSampleCount)
            {
                throw new ArgumentException(
                    $"Decoded field sample count {field.Samples.Length} does not match TBC frame spec {session.TbcFrameSpec.FieldSampleCount} for {paths.TbcPath}.");
            }
        }

        WriteVideoFields(session, paths, writtenFields);
        IReadOnlyList<TbcDecodedField> metadataFields = efmOutputWriter.Write(session, writtenFields);
        WriteMetadata(session, paths, metadataFields, writtenOrder, writtenFields);

        return new TbcFieldSequenceDecodeResult(
            true,
            $"Wrote {writtenFields.Count} TBC field(s) to {paths.TbcPath}",
            paths,
            fields,
            writtenFields.Count);
    }

    private static void WriteMetadata(
        DecodeSession session,
        TbcOutputPaths paths,
        IReadOnlyList<TbcDecodedField> fields,
        IReadOnlyList<TbcFieldOrderDecision>? fieldOrder,
        IReadOnlyList<TbcDecodedField>? fieldIdentities)
    {
        bool writeSqlite = session.Spec.Name == "ld" || session.ExecutionOptions.WriteDebugData;
        if (fields.Count == 0)
        {
            using (var metadata = new TbcOutputMetadataWriter.StreamingWriter(session, paths.JsonPath))
            {
                metadata.LeaveIncompleteJson();
            }

            if (writeSqlite)
            {
                TbcSqliteMetadataWriter.Write(session, fields, paths.DbPath!, fieldOrder, fieldIdentities);
            }

            return;
        }

        var header = TbcOutputMetadataWriter.BuildBatchHeader(session, fields);
        TbcProjectedField[] projected = TbcMetadataProjection.ProjectFields(
            session, fields, fieldOrder, fieldIdentities,
            message => DecodeSessionLogWriter.Append(session, "WARNING", message));
        TbcOutputMetadataWriter.WriteProjectedJson(session, header, projected, paths.JsonPath);
        if (writeSqlite)
        {
            TbcSqliteMetadataWriter.WriteProjected(session, projected, paths.DbPath!);
        }
    }

    private static void WriteVideoFields(
        DecodeSession session,
        TbcOutputPaths paths,
        IReadOnlyList<TbcDecodedField> fields)
    {
        using (FileStream tbc = DecodeOutputFile.Create(paths.TbcPath))
        {
            foreach (TbcDecodedField field in fields)
            {
                TbcOutputWriter.WriteFrame(tbc, field.Samples, session.TbcFrameSpec, field.OutputPayload);
            }
        }

        if (session.ChromaOptions?.WriteChroma == true
            && (fields.Count == 0 || fields.Any(static field => field.ChromaSamples is not null)))
        {
            using FileStream chroma = DecodeOutputFile.Create(paths.ChromaPath!);
            foreach (TbcDecodedField field in fields)
            {
                TbcOutputWriter.WriteChromaFrame(chroma, field.ChromaSamples, session.TbcFrameSpec, paths.ChromaPath);
            }
        }
    }
}
