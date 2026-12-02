using System.Numerics;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldEmissionPlan(
    IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> Writes,
    int PlannedCountBefore,
    bool AcceptsLaserDiscState);

// A decoded field may be dropped, emit one field, or emit a duplicate plus the new field.
internal sealed class TbcSequenceFieldAcceptance(
    DecodeSession session,
    bool retainFields,
    BigInteger requestedFields,
    bool limitByDecodedFields) : IDisposable
{
    private readonly List<TbcDecodedField>? _retainedFields = retainFields ? [] : null;
    private readonly TbcSequenceWritePlanner _order = new(session, deferTapeDiagnostics: true);

    internal int DecodedFieldCount { get; private set; }
    internal int PlannedFieldCount => _order.WrittenFieldCount;
    internal TbcFieldOrderDecision? LastDecision => _order.LastDecision;
    internal IReadOnlyList<(string Level, string Message)> LastDiagnostics => _order.LastDiagnostics;
    internal IReadOnlyList<TbcDecodedField> Fields => _retainedFields ?? [];

    internal bool HasFieldBudget => limitByDecodedFields
        ? DecodedFieldCount < requestedFields
        : PlannedFieldCount < requestedFields;

    internal void CountDecodedField() => DecodedFieldCount++;

    internal void RetainField(TbcDecodedField field) => _retainedFields?.Add(field);

    internal TbcFieldEmissionPlan Plan(TbcDecodedField field)
    {
        RetainField(field);
        int plannedCountBefore = PlannedFieldCount;
        IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> writes = _order.Add(field);
        bool acceptsLaserDiscState = false;
        if (session.Spec.Name == "ld")
        {
            for (int i = 0; i < writes.Count; i++)
            {
                var (emitted, decision) = writes[i];
                if (ReferenceEquals(emitted, field) && !decision.IsDuplicateField)
                {
                    acceptsLaserDiscState = true;
                    break;
                }
            }
        }

        return new TbcFieldEmissionPlan(writes, plannedCountBefore, acceptsLaserDiscState);
    }

    public void Dispose() => _order.Dispose();
}
