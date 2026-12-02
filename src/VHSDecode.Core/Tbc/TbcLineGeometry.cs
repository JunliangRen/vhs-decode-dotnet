using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Tbc;

internal static class TbcLineGeometry
{
    internal static ILineLocationInterpolator CreateInterpolator(
        IReadOnlyList<double> lineLocations,
        TbcLineInterpolationMethod interpolationMethod,
        double? nominalInputLineLength)
    {
        ArgumentNullException.ThrowIfNull(lineLocations);

        if (lineLocations.Count < 2)
        {
            throw new ArgumentException("At least two line locations are required.", nameof(lineLocations));
        }

        for (int i = 0; i < lineLocations.Count; i++)
        {
            if (!double.IsFinite(lineLocations[i]))
            {
                throw new ArgumentException("Line locations must be finite.", nameof(lineLocations));
            }
        }

        double nominalLineLength = nominalInputLineLength
            ?? Math.Max(1.0, MedianLineLength(lineLocations));
        return interpolationMethod switch
        {
            TbcLineInterpolationMethod.Quadratic when lineLocations.Count >= 3 =>
                new ScipySplineLineLocationInterpolator(lineLocations, nominalLineLength, degree: 2, natural: false),
            TbcLineInterpolationMethod.Cubic when lineLocations.Count >= 3 =>
                new ScipySplineLineLocationInterpolator(lineLocations, nominalLineLength, degree: 3, natural: true),
            _ => new LinearLineLocationInterpolator(lineLocations, nominalLineLength)
        };
    }

    private static double MedianLineLength(IReadOnlyList<double> lineLocations)
    {
        var lengths = new double[lineLocations.Count - 1];
        for (int i = 0; i < lengths.Length; i++)
        {
            lengths[i] = lineLocations[i + 1] - lineLocations[i];
        }

        return NumpyReduction.MedianFloat64(lengths);
    }

    internal interface ILineLocationInterpolator
    {
        int Count { get; }

        double NominalLineLength { get; }

        double Evaluate(double linePosition);

        double EvaluateDerivative(double linePosition, double inputScale);

        double EvaluateOutputPosition(int sampleIndex, int outputLineLength)
        {
            return Evaluate((double)sampleIndex / outputLineLength);
        }

        double EvaluateOutputDerivative(int sampleIndex, int outputLineLength)
        {
            return EvaluateDerivative(
                (double)sampleIndex / outputLineLength,
                1.0 / NominalLineLength);
        }
    }

    internal sealed class LinearLineLocationInterpolator(
        IReadOnlyList<double> locations,
        double nominalLineLength) : ILineLocationInterpolator
    {
        public int Count => locations.Count;

        public double NominalLineLength => nominalLineLength;

        public double Evaluate(double linePosition)
        {
            int left = Math.Clamp((int)Math.Floor(linePosition), 0, locations.Count - 2);
            double fraction = Math.Clamp(linePosition - left, 0.0, 1.0);
            return locations[left] + ((locations[left + 1] - locations[left]) * fraction);
        }

        public void FillOutputPositions(
            int firstSampleIndex,
            int outputLineLength,
            Span<double> destination)
        {
            double outputScale = nominalLineLength / outputLineLength;
            int sampleIndex = firstSampleIndex;
            int destinationIndex = 0;
            while (destinationIndex < destination.Length)
            {
                int left = sampleIndex / outputLineLength;
                double leftLocation = locations[left];
                double locationDelta = locations[left + 1] - leftLocation;
                int samplesThisLine = Math.Min(
                    outputLineLength - (sampleIndex % outputLineLength),
                    destination.Length - destinationIndex);
                int destinationEnd = destinationIndex + samplesThisLine;
                while (destinationIndex < destinationEnd)
                {
                    double scaledPosition = sampleIndex * outputScale;
                    double fraction = Math.Clamp(
                        (scaledPosition - (left * nominalLineLength))
                            / nominalLineLength,
                        0.0,
                        1.0);
                    destination[destinationIndex] = leftLocation + (locationDelta * fraction);
                    destinationIndex++;
                    sampleIndex++;
                }
            }
        }

        public double EvaluateDerivative(double linePosition, double inputScale)
        {
            int left = Math.Clamp((int)Math.Floor(linePosition), 0, locations.Count - 2);
            return (locations[left + 1] * inputScale) - (locations[left] * inputScale);
        }
    }

    private sealed class ScipySplineLineLocationInterpolator : ILineLocationInterpolator
    {
        private readonly double[] _knots;
        private readonly double[] _coefficients;
        private readonly int _degree;

        public ScipySplineLineLocationInterpolator(
            IReadOnlyList<double> locations,
            double nominalLineLength,
            int degree,
            bool natural)
        {
            Count = locations.Count;
            NominalLineLength = nominalLineLength;
            _degree = degree;
            _coefficients = BuildCoefficients(locations, nominalLineLength, degree, natural, out _knots);
        }

        public int Count { get; }

        public double NominalLineLength { get; }

        public double Evaluate(double linePosition)
        {
            return EvaluateSpline(linePosition * NominalLineLength, derivativeOrder: 0);
        }

        public double EvaluateDerivative(double linePosition, double inputScale)
        {
            return EvaluateSpline(linePosition * NominalLineLength, derivativeOrder: 1);
        }

        public double EvaluateOutputPosition(int sampleIndex, int outputLineLength)
        {
            return EvaluateSpline(sampleIndex * (NominalLineLength / outputLineLength), derivativeOrder: 0);
        }

        public double EvaluateOutputDerivative(int sampleIndex, int outputLineLength)
        {
            return EvaluateSpline(sampleIndex * (NominalLineLength / outputLineLength), derivativeOrder: 1);
        }

        private double EvaluateSpline(double position, int derivativeOrder)
        {
            int interval = FindInterval(_knots, _degree, position, _degree);
            Span<double> work = stackalloc double[8];
            ComputeBasis(_knots, _degree, position, interval, derivativeOrder, work);
            double value = 0.0;
            for (int i = 0; i <= _degree; i++)
            {
                value += _coefficients[interval + i - _degree] * work[i];
            }

            return value;
        }

        private static double[] BuildCoefficients(
            IReadOnlyList<double> values,
            double nominalLineLength,
            int degree,
            bool natural,
            out double[] knots)
        {
            int count = values.Count;
            var expectedLocations = new double[count];
            for (int i = 0; i < count; i++)
            {
                expectedLocations[i] = i * nominalLineLength;
            }

            int leftDerivativeCount = natural ? 1 : 0;
            if (natural)
            {
                knots = new double[count + (2 * degree)];
                for (int i = 0; i < degree; i++)
                {
                    knots[i] = expectedLocations[0];
                    knots[knots.Length - 1 - i] = expectedLocations[^1];
                }

                expectedLocations.CopyTo(knots, degree);
            }
            else
            {
                knots = new double[count + degree + 1];
                for (int i = 0; i <= degree; i++)
                {
                    knots[i] = expectedLocations[0];
                    knots[knots.Length - 1 - i] = expectedLocations[^1];
                }

                var midpoints = new double[count - 1];
                for (int i = 0; i < midpoints.Length; i++)
                {
                    midpoints[i] = (expectedLocations[i + 1] + expectedLocations[i]) / 2.0;
                }

                for (int i = 1; i < midpoints.Length - 1; i++)
                {
                    knots[degree + i] = midpoints[i];
                }
            }

            int coefficientCount = knots.Length - degree - 1;
            var band = new double[(3 * degree) + 1, coefficientCount];
            var basisBuffer = new double[(2 * degree) + 2];
            for (int row = 0; row < count; row++)
            {
                int interval = FindInterval(knots, degree, expectedLocations[row], degree);
                ComputeBasis(
                    knots,
                    degree,
                    expectedLocations[row],
                    interval,
                    derivativeOrder: 0,
                    basisBuffer);
                int fullRow = row + leftDerivativeCount;
                for (int a = 0; a <= degree; a++)
                {
                    int column = interval - degree + a;
                    int bandRow = (2 * degree) + fullRow - column;
                    band[bandRow, column] = basisBuffer[a];
                }
            }

            if (natural)
            {
                FillDerivativeRow(knots, degree, expectedLocations[0], fullRow: 0, band, basisBuffer);
                FillDerivativeRow(knots, degree, expectedLocations[^1], coefficientCount - 1, band, basisBuffer);
            }

            var rightHandSide = new double[coefficientCount];
            for (int i = 0; i < values.Count; i++)
            {
                rightHandSide[i + leftDerivativeCount] = values[i];
            }

            SolveGeneralBand(band, degree, degree, rightHandSide);
            return rightHandSide;
        }

        private static void FillDerivativeRow(
            double[] knots,
            int degree,
            double position,
            int fullRow,
            double[,] band,
            double[] basisBuffer)
        {
            int interval = FindInterval(knots, degree, position, degree);
            ComputeBasis(knots, degree, position, interval, derivativeOrder: 2, basisBuffer);
            for (int a = 0; a <= degree; a++)
            {
                int column = interval - degree + a;
                int bandRow = (2 * degree) + fullRow - column;
                band[bandRow, column] = basisBuffer[a];
            }
        }

        private static void SolveGeneralBand(
            double[,] band,
            int lowerBands,
            int upperBands,
            double[] rightHandSide)
        {
            int count = rightHandSide.Length;
            int diagonalRow = upperBands + lowerBands;
            var pivots = new int[count];
            int lastUpdatedColumn = 0;
            for (int column = 0; column < count; column++)
            {
                if (column + diagonalRow < count)
                {
                    for (int row = 0; row < lowerBands; row++)
                    {
                        band[row, column + diagonalRow] = 0.0;
                    }
                }

                int multiplierCount = Math.Min(lowerBands, count - 1 - column);
                int pivotOffset = 0;
                double pivotMagnitude = Math.Abs(band[diagonalRow, column]);
                for (int i = 1; i <= multiplierCount; i++)
                {
                    double magnitude = Math.Abs(band[diagonalRow + i, column]);
                    if (magnitude > pivotMagnitude)
                    {
                        pivotMagnitude = magnitude;
                        pivotOffset = i;
                    }
                }

                pivots[column] = column + pivotOffset;
                if (band[diagonalRow + pivotOffset, column] == 0.0)
                {
                    throw new InvalidOperationException("Spline collocation matrix is singular.");
                }

                lastUpdatedColumn = Math.Max(
                    lastUpdatedColumn,
                    Math.Min(column + upperBands + pivotOffset, count - 1));
                if (pivotOffset != 0)
                {
                    for (int offset = 0; offset <= lastUpdatedColumn - column; offset++)
                    {
                        int targetColumn = column + offset;
                        int firstRow = diagonalRow + pivotOffset - offset;
                        int secondRow = diagonalRow - offset;
                        (band[firstRow, targetColumn], band[secondRow, targetColumn]) =
                            (band[secondRow, targetColumn], band[firstRow, targetColumn]);
                    }
                }

                if (multiplierCount == 0)
                {
                    continue;
                }

                double scale = 1.0 / band[diagonalRow, column];
                for (int row = 1; row <= multiplierCount; row++)
                {
                    band[diagonalRow + row, column] *= scale;
                }

                for (int targetColumn = column + 1; targetColumn <= lastUpdatedColumn; targetColumn++)
                {
                    int columnOffset = targetColumn - column - 1;
                    double multiplier = -band[diagonalRow - 1 - columnOffset, targetColumn];
                    for (int row = 1; row <= multiplierCount; row++)
                    {
                        band[diagonalRow + row - 1 - columnOffset, targetColumn] +=
                            band[diagonalRow + row, column] * multiplier;
                    }
                }
            }

            for (int column = 0; column < count - 1; column++)
            {
                int multiplierCount = Math.Min(lowerBands, count - 1 - column);
                int pivot = pivots[column];
                if (pivot != column)
                {
                    (rightHandSide[pivot], rightHandSide[column]) =
                        (rightHandSide[column], rightHandSide[pivot]);
                }

                double multiplier = -rightHandSide[column];
                for (int row = 1; row <= multiplierCount; row++)
                {
                    rightHandSide[column + row] += band[diagonalRow + row, column] * multiplier;
                }
            }

            int upperTriangleBands = lowerBands + upperBands;
            for (int column = count - 1; column >= 0; column--)
            {
                rightHandSide[column] /= band[diagonalRow, column];
                double multiplier = -rightHandSide[column];
                int firstRow = Math.Max(0, column - upperTriangleBands);
                for (int row = firstRow; row < column; row++)
                {
                    rightHandSide[row] +=
                        band[diagonalRow + row - column, column] * multiplier;
                }
            }
        }

        private static int FindInterval(
            double[] knots,
            int degree,
            double position,
            int previousInterval)
        {
            int coefficientCount = knots.Length - degree - 1;
            int interval = degree < previousInterval && previousInterval < coefficientCount
                ? previousInterval
                : degree;
            while (position < knots[interval] && interval != degree)
            {
                interval--;
            }

            interval++;
            while (position >= knots[interval] && interval != coefficientCount)
            {
                interval++;
            }

            return interval - 1;
        }

        private static void ComputeBasis(
            double[] knots,
            int degree,
            double position,
            int interval,
            int derivativeOrder,
            Span<double> work)
        {
            Span<double> values = work[..(degree + 1)];
            Span<double> previous = work[(degree + 1)..];
            values[0] = 1.0;
            for (int j = 1; j <= degree - derivativeOrder; j++)
            {
                values[..j].CopyTo(previous);
                values[0] = 0.0;
                for (int n = 1; n <= j; n++)
                {
                    int index = interval + n;
                    double upperKnot = knots[index];
                    double lowerKnot = knots[index - j];
                    if (upperKnot == lowerKnot)
                    {
                        values[n] = 0.0;
                        continue;
                    }

                    double weight = previous[n - 1] / (upperKnot - lowerKnot);
                    values[n - 1] += weight * (upperKnot - position);
                    values[n] = weight * (position - lowerKnot);
                }
            }

            for (int j = degree - derivativeOrder + 1; j <= degree; j++)
            {
                values[..j].CopyTo(previous);
                values[0] = 0.0;
                for (int n = 1; n <= j; n++)
                {
                    int index = interval + n;
                    double upperKnot = knots[index];
                    double lowerKnot = knots[index - j];
                    if (upperKnot == lowerKnot)
                    {
                        values[n] = 0.0;
                        continue;
                    }

                    double weight = j * previous[n - 1] / (upperKnot - lowerKnot);
                    values[n - 1] -= weight;
                    values[n] = weight;
                }
            }
        }
    }
}
