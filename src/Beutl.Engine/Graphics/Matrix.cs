using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json.Serialization;

using Beutl.Converters;
using Beutl.Graphics.Transformation;
using Beutl.Utilities;

namespace Beutl.Graphics;

/// <summary>
/// A 3x3 matrix.
/// </summary>
/// <remarks>Matrix layout:
///         | 1st col | 2nd col | 3r col |
/// 1st row | scaleX  | skewY   | persX  |
/// 2nd row | skewX   | scaleY  | persY  |
/// 3rd row | transX  | transY  | persZ  |
/// 
/// Note: Skia.SkMatrix uses a transposed layout (where for example skewX/skewY and perspp0/tranX are swapped).
/// </remarks>
/// <param name="scaleX">The first element of the first row.</param>
/// <param name="skewY">The second element of the first row.</param>
/// <param name="persX">The third element of the first row.</param>
/// <param name="skewX">The first element of the second row.</param>
/// <param name="scaleY">The second element of the second row.</param>
/// <param name="persY">The third element of the second row.</param>
/// <param name="offsetX">The first element of the third row.</param>
/// <param name="offsetY">The second element of the third row.</param>
/// <param name="persZ">The third element of the third row.</param>
[JsonConverter(typeof(MatrixJsonConverter))]
[TypeConverter(typeof(MatrixConverter))]
public readonly struct Matrix(
    float scaleX, float skewY, float persX,
    float skewX, float scaleY, float persY,
    float offsetX, float offsetY, float persZ)
    : IEquatable<Matrix>,
      IParsable<Matrix>,
      ISpanParsable<Matrix>,
      IMultiplyOperators<Matrix, Matrix, Matrix>,
      IUnaryNegationOperators<Matrix, Matrix>,
      ITupleConvertible<Matrix, float>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Matrix"/> struct (equivalent to a 2x3 Matrix without perspective).
    /// </summary>
    /// <param name="scaleX">The first element of the first row.</param>
    /// <param name="skewY">The second element of the first row.</param>
    /// <param name="skewX">The first element of the second row.</param>
    /// <param name="scaleY">The second element of the second row.</param>
    /// <param name="offsetX">The first element of the third row.</param>
    /// <param name="offsetY">The second element of the third row.</param>
    public Matrix(
        float scaleX, float skewY,
        float skewX, float scaleY,
        float offsetX, float offsetY)
        : this(
              scaleX, skewY, 0,
              skewX, scaleY, 0,
              offsetX, offsetY, 1)
    {
    }

    /// <summary>
    /// Returns the multiplicative identity matrix.
    /// </summary>
    public static Matrix Identity { get; } = new Matrix(
        1.0f, 0.0f, 0.0f,
        0.0f, 1.0f, 0.0f,
        0.0f, 0.0f, 1.0f);

    /// <summary>
    /// Returns whether the matrix is the identity matrix.
    /// </summary>
    public bool IsIdentity => Equals(Identity);

    /// <summary>
    /// HasInverse Property - returns true if this matrix is invertible, false otherwise.
    /// </summary>
    public bool HasInverse => !MathUtilities.IsZero(GetDeterminant());

    /// <summary>
    /// The first element of the first row (scaleX).
    /// </summary>
    public float M11 { get; } = scaleX;

    /// <summary>
    /// The second element of the first row (skewY).
    /// </summary>
    public float M12 { get; } = skewY;

    /// <summary>
    /// The third element of the first row (persX: input x-axis perspective factor).
    /// </summary>
    public float M13 { get; } = persX;

    /// <summary>
    /// The first element of the second row (skewX).
    /// </summary>
    public float M21 { get; } = skewX;

    /// <summary>
    /// The second element of the second row (scaleY).
    /// </summary>
    public float M22 { get; } = scaleY;

    /// <summary>
    /// The third element of the second row (persY: input y-axis perspective factor).
    /// </summary>
    public float M23 { get; } = persY;

    /// <summary>
    /// The first element of the third row (offsetX/translateX).
    /// </summary>
    public float M31 { get; } = offsetX;

    /// <summary>
    /// The second element of the third row (offsetY/translateY).
    /// </summary>
    public float M32 { get; } = offsetY;

    /// <summary>
    /// The third element of the third row (persZ: perspective scale factor).
    /// </summary>
    public float M33 { get; } = persZ;

    static int ITupleConvertible<Matrix, float>.TupleLength => 9;

    /// <summary>
    /// Multiplies two matrices together and returns the resulting matrix.
    /// </summary>
    /// <param name="value1">The first source matrix.</param>
    /// <param name="value2">The second source matrix.</param>
    /// <returns>The product matrix.</returns>
    public static Matrix operator *(Matrix value1, Matrix value2)
    {
        return new Matrix(
            (value1.M11 * value2.M11) + (value1.M12 * value2.M21) + (value1.M13 * value2.M31),
            (value1.M11 * value2.M12) + (value1.M12 * value2.M22) + (value1.M13 * value2.M32),
            (value1.M11 * value2.M13) + (value1.M12 * value2.M23) + (value1.M13 * value2.M33),
            (value1.M21 * value2.M11) + (value1.M22 * value2.M21) + (value1.M23 * value2.M31),
            (value1.M21 * value2.M12) + (value1.M22 * value2.M22) + (value1.M23 * value2.M32),
            (value1.M21 * value2.M13) + (value1.M22 * value2.M23) + (value1.M23 * value2.M33),
            (value1.M31 * value2.M11) + (value1.M32 * value2.M21) + (value1.M33 * value2.M31),
            (value1.M31 * value2.M12) + (value1.M32 * value2.M22) + (value1.M33 * value2.M32),
            (value1.M31 * value2.M13) + (value1.M32 * value2.M23) + (value1.M33 * value2.M33));
    }

    /// <summary>
    /// Inverts the given matrix.
    /// </summary>
    /// <param name="value">The source matrix.</param>
    /// <returns>The inverted matrix.</returns>
    public static Matrix operator -(Matrix value)
    {
        return value.Invert();
    }

    /// <summary>
    /// Returns a boolean indicating whether the given matrices are equal.
    /// </summary>
    /// <param name="value1">The first source matrix.</param>
    /// <param name="value2">The second source matrix.</param>
    /// <returns>True if the matrices are equal; False otherwise.</returns>
    public static bool operator ==(Matrix value1, Matrix value2)
    {
        return value1.Equals(value2);
    }

    /// <summary>
    /// Returns a boolean indicating whether the given matrices are not equal.
    /// </summary>
    /// <param name="value1">The first source matrix.</param>
    /// <param name="value2">The second source matrix.</param>
    /// <returns>True if the matrices are not equal; False if they are equal.</returns>
    public static bool operator !=(Matrix value1, Matrix value2)
    {
        return !value1.Equals(value2);
    }

    /// <summary>
    /// Creates a rotation matrix using the given rotation in radians.
    /// </summary>
    /// <param name="radians">The amount of rotation, in radians.</param>
    /// <returns>A rotation matrix.</returns>
    public static Matrix CreateRotation(float radians)
    {
        float cos = MathF.Cos(radians);
        float sin = MathF.Sin(radians);
        return new Matrix(cos, sin, -sin, cos, 0, 0);
    }

    /// <summary>
    /// Creates a skew matrix from the given axis skew angles in radians.
    /// </summary>
    /// <param name="xAngle">The amount of skew along the X-axis, in radians.</param>
    /// <param name="yAngle">The amount of skew along the Y-axis, in radians.</param>
    /// <returns>A skew matrix.</returns>
    public static Matrix CreateSkew(float xAngle, float yAngle)
    {
        float tanX = MathF.Tan(xAngle);
        float tanY = MathF.Tan(yAngle);
        return new Matrix(1.0f, tanY, tanX, 1.0f, 0.0f, 0.0f);
    }

    /// <summary>
    /// Creates a scale matrix from the given X and Y components.
    /// </summary>
    /// <param name="xScale">Value to scale by on the X-axis.</param>
    /// <param name="yScale">Value to scale by on the Y-axis.</param>
    /// <returns>A scaling matrix.</returns>
    public static Matrix CreateScale(float xScale, float yScale)
    {
        return new Matrix(xScale, 0, 0, yScale, 0, 0);
    }

    /// <summary>
    /// Creates a scale matrix from the given vector scale.
    /// </summary>
    /// <param name="scales">The scale to use.</param>
    /// <returns>A scaling matrix.</returns>
    public static Matrix CreateScale(Vector scales)
    {
        return CreateScale(scales.X, scales.Y);
    }

    /// <summary>
    /// Creates a translation matrix from the given vector.
    /// </summary>
    /// <param name="position">The translation position.</param>
    /// <returns>A translation matrix.</returns>
    public static Matrix CreateTranslation(Vector position)
    {
        return CreateTranslation(position.X, position.Y);
    }

    /// <summary>
    /// Creates a translation matrix from the given X and Y components.
    /// </summary>
    /// <param name="xPosition">The X position.</param>
    /// <param name="yPosition">The Y position.</param>
    /// <returns>A translation matrix.</returns>
    public static Matrix CreateTranslation(float xPosition, float yPosition)
    {
        return new Matrix(1.0f, 0.0f, 0.0f, 1.0f, xPosition, yPosition);
    }

    /// <summary>
    /// Appends another matrix as post-multiplication operation.
    /// Equivalent to this * value;
    /// </summary>
    /// <param name="value">A matrix.</param>
    /// <returns>Post-multiplied matrix.</returns>
    public Matrix Append(Matrix value)
    {
        return this * value;
    }

    /// <summary>
    /// Prepends another matrix as pre-multiplication operation.
    /// Equivalent to value * this;
    /// </summary>
    /// <param name="value">A matrix.</param>
    /// <returns>Pre-multiplied matrix.</returns>
    public Matrix Prepend(Matrix value)
    {
        return value * this;
    }

    /// <summary>
    /// Calculates the determinant for this matrix.
    /// </summary>
    /// <returns>The determinant.</returns>
    /// <remarks>
    /// The determinant is calculated by expanding the matrix with a third column whose
    /// values are (0,0,1).
    /// </remarks>
    public float GetDeterminant()
    {
        // implemented using "Laplace expansion":
        return M11 * (M22 * M33 - M23 * M32)
             - M12 * (M21 * M33 - M23 * M31)
             + M13 * (M21 * M32 - M22 * M31);
    }

    /// <summary>
    ///  Transforms the point with the matrix
    /// </summary>
    /// <param name="p">The point to be transformed</param>
    /// <returns>The transformed point</returns>
    public Point Transform(Point p)
    {
        Point transformedResult;

        // If this matrix contains a non-affine transform with need to extend
        // the point to a 3D vector and flatten it back for 2d display
        // by multiplying X and Y with the inverse of the Z axis.
        // The code below also works with affine transformations, but for performance (and compatibility)
        // reasons we will use the more complex calculation only if necessary
        if (ContainsPerspective())
        {
            var m44 = new Matrix4x4(
                M11, M12, M13, 0,
                M21, M22, M23, 0,
                M31, M32, M33, 0,
                0, 0, 0, 1
            );

            var vector = new Vector3(p.X, p.Y, 1);
