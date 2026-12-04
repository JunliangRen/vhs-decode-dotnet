namespace VHSDecode.Core.HiFi;

internal sealed class HiFiSpectralMatrix<T>
{
    internal HiFiSpectralMatrix(int rows, int columns)
        : this(rows, columns, new T[checked(rows * columns)])
    {
    }

    internal HiFiSpectralMatrix(int rows, int columns, T[] values)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length != checked(rows * columns))
        {
            throw new ArgumentException(
                "Spectral matrix storage does not match its dimensions.",
                nameof(values));
        }

        Rows = rows;
        Columns = columns;
        Values = values;
    }

    internal int Rows { get; }
    internal int Columns { get; }
    internal T[] Values { get; }

    internal ref T this[int row, int column]
        => ref Values[(row * Columns) + column];
}
