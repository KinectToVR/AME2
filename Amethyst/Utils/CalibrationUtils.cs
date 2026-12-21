using System.Numerics;

namespace Amethyst.Utils;

public static class JacobiSvd
{
    public static (Vector3 translation, Quaternion rotation) RecoverTransformation(Vector3[] originalPoints, Vector3[] transformedPoints)
    {
        int N = originalPoints.Length;
        if (N == 0 || transformedPoints.Length != N)
            return (Vector3.Zero, Quaternion.Identity);

        // Step 1: Calculate centroids
        Vector3 centroidOriginal = Vector3.Zero;
        Vector3 centroidTransformed = Vector3.Zero;

        for (int i = 0; i < N; i++)
        {
            centroidOriginal += originalPoints[i];
            centroidTransformed += transformedPoints[i];
        }

        centroidOriginal /= N;
        centroidTransformed /= N;

        // Step 2: Center the points
        Vector3[] centeredOriginal = new Vector3[N];
        Vector3[] centeredTransformed = new Vector3[N];

        for (int i = 0; i < N; i++)
        {
            centeredOriginal[i] = originalPoints[i] - centroidOriginal;
            centeredTransformed[i] = transformedPoints[i] - centroidTransformed;
        }

        // Step 3: Build cross-covariance matrix H = sum(pi * qi^T)
        float[][] H = MatMake(3, 3);

        for (int i = 0; i < N; i++)
        {
            Vector3 p = centeredOriginal[i];
            Vector3 q = centeredTransformed[i];

            H[0][0] += p.X * q.X;
            H[0][1] += p.X * q.Y;
            H[0][2] += p.X * q.Z;
            H[1][0] += p.Y * q.X;
            H[1][1] += p.Y * q.Y;
            H[1][2] += p.Y * q.Z;
            H[2][0] += p.Z * q.X;
            H[2][1] += p.Z * q.Y;
            H[2][2] += p.Z * q.Z;
        }

        // Step 4: Apply SVD to H (H = U * S * V^T)
        SVD_Jacobi(H, out float[][] U, out float[][] Vh, out float[] s);

        // Ensure U is a full 3x3 orthonormal basis (handles rank-2 coplanar 3-point calibration)
        CompleteOrthonormalBasis3x3(U, s);

        // Step 5: Compute rotation matrix R = V * U^T
        float[][] V = MatTranspose(Vh);
        float[][] Ut = MatTranspose(U);
        float[][] R = MatProduct(V, Ut);

        // Special reflection case (matches Eigen Kabsch / Amethyst.Support::SVD)
        if (Determinant3x3(R) < 0.0f)
        {
            V[0][2] *= -1.0f;
            V[1][2] *= -1.0f;
            V[2][2] *= -1.0f;
            R = MatProduct(V, Ut);
        }

        // Step 6: Convert rotation matrix to unit quaternion
        Quaternion recoveredRotation = Quaternion.Normalize(QuaternionFromRotationMatrix(R));

        // Step 7: Recover translation
        Vector3 recoveredTranslation = centroidTransformed - Vector3.Transform(centroidOriginal, recoveredRotation);

        return (recoveredTranslation, recoveredRotation);
    }

    static float Determinant3x3(float[][] m)
    {
        return m[0][0] * (m[1][1] * m[2][2] - m[1][2] * m[2][1])
             - m[0][1] * (m[1][0] * m[2][2] - m[1][2] * m[2][0])
             + m[0][2] * (m[1][0] * m[2][1] - m[1][1] * m[2][0]);
    }

    static void CompleteOrthonormalBasis3x3(float[][] U, float[] s)
    {
        var c0Valid = s[0] > 0.0f && VecNorm(MatGetColumn(U, 0)) > 1e-6f;
        var c1Valid = s[1] > 0.0f && VecNorm(MatGetColumn(U, 1)) > 1e-6f;
        var c2Valid = s[2] > 0.0f && VecNorm(MatGetColumn(U, 2)) > 1e-6f;

        if (c0Valid && c1Valid && c2Valid)
            return;

        if (!c0Valid)
        {
            U[0][0] = 1f; U[1][0] = 0f; U[2][0] = 0f;
            U[0][1] = 0f; U[1][1] = 1f; U[2][1] = 0f;
            U[0][2] = 0f; U[1][2] = 0f; U[2][2] = 1f;
            return;
        }

        var u0 = Vector3.Normalize(new Vector3(U[0][0], U[1][0], U[2][0]));
        Vector3 u1;
        if (c1Valid)
        {
            u1 = new Vector3(U[0][1], U[1][1], U[2][1]);
            u1 -= Vector3.Dot(u1, u0) * u0;
            u1 = u1.LengthSquared() > 1e-6f
                ? Vector3.Normalize(u1)
                : PickOrthogonal(u0);
        }
        else
        {
            u1 = PickOrthogonal(u0);
        }

        var u2 = Vector3.Normalize(Vector3.Cross(u0, u1));

        U[0][0] = u0.X; U[1][0] = u0.Y; U[2][0] = u0.Z;
        U[0][1] = u1.X; U[1][1] = u1.Y; U[2][1] = u1.Z;
        U[0][2] = u2.X; U[1][2] = u2.Y; U[2][2] = u2.Z;
    }

    static Vector3 PickOrthogonal(Vector3 u)
    {
        var axis = MathF.Abs(u.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        return Vector3.Normalize(Vector3.Cross(u, axis));
    }

    static Quaternion QuaternionFromRotationMatrix(float[][] R)
    {
        // Convert 3x3 rotation matrix to quaternion
        // Using Shepperd's method for numerical stability

        float trace = R[0][0] + R[1][1] + R[2][2];

        if (trace > 0)
        {
            float s = (float)Math.Sqrt(trace + 1.0f) * 2; // s = 4 * qw
            float w = 0.25f * s;
            float x = (R[2][1] - R[1][2]) / s;
            float y = (R[0][2] - R[2][0]) / s;
            float z = (R[1][0] - R[0][1]) / s;
            return new Quaternion(x, y, z, w);
        }
        else if ((R[0][0] > R[1][1]) && (R[0][0] > R[2][2]))
        {
            float s = (float)Math.Sqrt(1.0f + R[0][0] - R[1][1] - R[2][2]) * 2; // s = 4 * qx
            float w = (R[2][1] - R[1][2]) / s;
            float x = 0.25f * s;
            float y = (R[0][1] + R[1][0]) / s;
            float z = (R[0][2] + R[2][0]) / s;
            return new Quaternion(x, y, z, w);
        }
        else if (R[1][1] > R[2][2])
        {
            float s = (float)Math.Sqrt(1.0f + R[1][1] - R[0][0] - R[2][2]) * 2; // s = 4 * qy
            float w = (R[0][2] - R[2][0]) / s;
            float x = (R[0][1] + R[1][0]) / s;
            float y = 0.25f * s;
            float z = (R[1][2] + R[2][1]) / s;
            return new Quaternion(x, y, z, w);
        }
        else
        {
            float s = (float)Math.Sqrt(1.0f + R[2][2] - R[0][0] - R[1][1]) * 2; // s = 4 * qz
            float w = (R[1][0] - R[0][1]) / s;
            float x = (R[0][2] + R[2][0]) / s;
            float y = (R[1][2] + R[2][1]) / s;
            float z = 0.25f * s;
            return new Quaternion(x, y, z, w);
        }
    }

    static void SVD_Jacobi(float[][] M, out float[][] U,
        out float[][] Vh, out float[] s)
    {
        float DBL_EPSILON = 1.0e-7f;

        float[][] A = MatCopy(M); // working U
        int m = A.Length;
        int n = A[0].Length;
        float[][] Q = MatIdentity(n); // working V
        float[] t = new float[n]; // working s

        // initialize counters
        int count = 1;
        int sweep = 0;
        //int sweepmax = 5 * n;

        float tolerance = 10 * m * DBL_EPSILON; // heuristic

        // Always do at least 12 sweeps
        int sweepmax = Math.Max(5 * n, 12); // heuristic

        // store the column error estimates in St for use
        // during orthogonalization

        for (int j = 0; j < n; ++j)
        {
            float[] cj = MatGetColumn(A, j);
            float sj = VecNorm(cj);
            t[j] = DBL_EPSILON * sj;
        }

        // orthogonalize A by plane rotations
        while (count > 0 && sweep <= sweepmax)
        {
            // initialize rotation counter
            count = n * (n - 1) / 2;

            for (int j = 0; j < n - 1; ++j)
            {
                for (int k = j + 1; k < n; ++k)
                {
                    float cosine, sine;

                    float[] cj = MatGetColumn(A, j);
                    float[] ck = MatGetColumn(A, k);

                    float p = 2.0f * VecDot(cj, ck);
                    float a = VecNorm(cj);
                    float b = VecNorm(ck);

                    float q = a * a - b * b;
                    float v = Hypot(p, q);

                    // test for columns j,k orthogonal,
                    // or dominant errors 
                    float abserr_a = t[j];
                    float abserr_b = t[k];

                    bool sorted = (a >= b);
                    bool orthog = (Math.Abs(p) <=
                                   tolerance * (a * b));
                    bool noisya = (a < abserr_a);
                    bool noisyb = (b < abserr_b);

                    if (sorted && (orthog ||
                                   noisya || noisyb))
                    {
                        --count;
                        continue;
                    }

                    // calculate rotation angles
                    if (v == 0 || !sorted)
                    {
                        cosine = 0.0f;
                        sine = 1.0f;
                    }
                    else
                    {
                        cosine = (float)Math.Sqrt((v + q) / (2.0f * v));
                        sine = p / (2.0f * v * cosine);
                    }

                    // apply rotation to A (U)
                    for (int i = 0; i < m; ++i)
                    {
                        float Aik = A[i][k];
                        float Aij = A[i][j];
                        A[i][j] = Aij * cosine + Aik * sine;
                        A[i][k] = -Aij * sine + Aik * cosine;
                    }

                    // update singular values
                    t[j] = Math.Abs(cosine) * abserr_a +
                           Math.Abs(sine) * abserr_b;
                    t[k] = Math.Abs(sine) * abserr_a +
                           Math.Abs(cosine) * abserr_b;

                    // apply rotation to Q (V)
                    for (int i = 0; i < n; ++i)
                    {
                        float Qij = Q[i][j];
                        float Qik = Q[i][k];
                        Q[i][j] = Qij * cosine + Qik * sine;
                        Q[i][k] = -Qij * sine + Qik * cosine;
                    } // i
                } // k
            } // j

            ++sweep;
        } // while

        //  compute singular values
        float prevNorm = -1.0f;

        for (int j = 0; j < n; ++j)
        {
            float[] column = MatGetColumn(A, j);
            float norm = VecNorm(column);

            // determine if singular value is zero
            if (norm == 0.0f || prevNorm == 0.0f
                             || (j > 0 &&
                                 norm <= tolerance * prevNorm))
            {
                t[j] = 0.0f;
                for (int i = 0; i < m; ++i)
                    A[i][j] = 0.0f;
                prevNorm = 0.0f;
            }
            else
            {
                t[j] = norm;
                for (int i = 0; i < m; ++i)
                    A[i][j] = A[i][j] * 1.0f / norm;
                prevNorm = norm;
            }
        }

        if (count > 0)
        {
            Logger.Warn("Jacobi SVD iterations did not fully converge");
        }

        U = A;
        Vh = MatTranspose(Q);
        s = t;

        // to sync with default np.linalg.svd() shapes:
        // if m < n, extract 1st m columns of U
        //   extract 1st m values of s
        //   extract 1st m rows of Vh

        if (m < n)
        {
            U = MatExtractFirstColumns(U, m);
            s = VecExtractFirst(s, m);
            Vh = MatExtractFirstRows(Vh, m);
        }
    } // SVD_Jacobi()

    // === helper functions =================================
    //
    // MatMake, MatCopy, MatIdentity, MatGetColumn,
    // MatExtractFirstColumns, MatExtractFirstRows,
    // MatTranspose, MatDiag, MatProduct, VecNorm, VecDot,
    // Hypot, VecExtractFirst, MatShow, VecShow
    //
    // ======================================================

    static float[][] MatMake(int r, int c)
    {
        float[][] result = new float[r][];
        for (int i = 0; i < r; ++i)
            result[i] = new float[c];
        return result;
    }

    static float[][] MatCopy(float[][] m)
    {
        int r = m.Length;
        int c = m[0].Length;
        float[][] result = MatMake(r, c);
        for (int i = 0; i < r; ++i)
        for (int j = 0; j < c; ++j)
            result[i][j] = m[i][j];
        return result;
    }

    static float[][] MatIdentity(int n)
    {
        float[][] result = MatMake(n, n);
        for (int i = 0; i < n; ++i)
            result[i][i] = 1.0f;
        return result;
    }

    static float[] MatGetColumn(float[][] m, int j)
    {
        int rows = m.Length;
        float[] result = new float[rows];
        for (int i = 0; i < rows; ++i)
            result[i] = m[i][j];
        return result;
    }

    static float[][] MatExtractFirstColumns(float[][] src,
        int n)
    {
        int nRows = src.Length;
        // int nCols = src[0].Length;
        float[][] result = MatMake(nRows, n);
        for (int i = 0; i < nRows; ++i)
        for (int j = 0; j < n; ++j)
            result[i][j] = src[i][j];
        return result;
    }

    static float[][] MatExtractFirstRows(float[][] src,
        int n)
    {
        // int nRows = src.Length;
        int nCols = src[0].Length;
        float[][] result = MatMake(n, nCols);
        for (int i = 0; i < n; ++i)
        for (int j = 0; j < nCols; ++j)
            result[i][j] = src[i][j];
        return result;
    }

    static float[][] MatTranspose(float[][] m)
    {
        int r = m.Length;
        int c = m[0].Length;
        float[][] result = MatMake(c, r);
        for (int i = 0; i < r; ++i)
        for (int j = 0; j < c; ++j)
            result[j][i] = m[i][j];
        return result;
    }

    static float[][] MatDiag(float[] vec)
    {
        int n = vec.Length;
        float[][] result = MatMake(n, n);
        for (int i = 0; i < n; ++i)
            result[i][i] = vec[i];
        return result;
    }

    static float[][] MatProduct(float[][] matA,
        float[][] matB)
    {
        int aRows = matA.Length;
        int aCols = matA[0].Length;
        int bRows = matB.Length;
        int bCols = matB[0].Length;
        if (aCols != bRows)
            throw new Exception("Non-conformable matrices");

        float[][] result = MatMake(aRows, bCols);

        for (int i = 0; i < aRows; ++i)
        for (int j = 0; j < bCols; ++j)
        for (int k = 0; k < aCols; ++k)
            result[i][j] += matA[i][k] * matB[k][j];

        return result;
    }

    static float VecNorm(float[] vec)
    {
        float sum = 0.0f;
        int n = vec.Length;
        for (int i = 0; i < n; ++i)
            sum += vec[i] * vec[i];
        return (float)Math.Sqrt(sum);
    }

    static float VecDot(float[] v1, float[] v2)
    {
        int n = v1.Length;
        float sum = 0.0f;
        for (int i = 0; i < n; ++i)
            sum += v1[i] * v2[i];
        return sum;
    }

    static float Hypot(float x, float y)
    {
        // fancy sqrt(x^2 + y^2)
        float xabs = Math.Abs(x);
        float yabs = Math.Abs(y);
        float min, max;

        if (xabs < yabs)
        {
            min = xabs;
            max = yabs;
        }
        else
        {
            min = yabs;
            max = xabs;
        }

        if (min == 0)
            return max;

        float u = min / max;
        return max * (float)Math.Sqrt(1 + u * u);
    }

    static float[] VecExtractFirst(float[] vec, int n)
    {
        float[] result = new float[n];
        for (int i = 0; i < n; ++i)
            result[i] = vec[i];
        return result;
    }

    // ------------------------------------------------------

    static void MatShow(float[][] m,
        int dec, int wid)
    {
        for (int i = 0; i < m.Length; ++i)
        {
            for (int j = 0; j < m[0].Length; ++j)
            {
                float v = m[i][j];
                if (Math.Abs(v) < 1.0e-8) v = 0.0f; // hack
                Console.Write(v.ToString("F" + dec).PadLeft(wid));
            }

            Console.WriteLine("");
        }
    }

    // ------------------------------------------------------

    static void VecShow(float[] vec,
        int dec, int wid)
    {
        for (int i = 0; i < vec.Length; ++i)
        {
            float x = vec[i];
            if (Math.Abs(x) < 1.0e-8) x = 0.0f;
            Console.Write(x.ToString("F" + dec).PadLeft(wid));
        }

        Console.WriteLine("");
    }
}
