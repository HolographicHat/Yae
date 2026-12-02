/* * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * *
 * References:
 *   https://en.wikipedia.org/wiki/Mersenne_Twister
 *   http://www.math.sci.hiroshima-u.ac.jp/m-mat/MT/VERSIONS/C-LANG/mt19937-64.c
 * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * */

// ReSharper disable InconsistentNaming
// ReSharper disable ArrangeRedundantParentheses

namespace YaeAchievement.Network;

public class MT19937 {

    private const uint N = 312;
    private const uint M = 156;
    private const ulong MatrixA = 0xB5026F5AA96619E9;
    private const ulong UpperMask = 0xFFFFFFFF80000000;
    private const ulong LowerMask = 0X7FFFFFFF;

    private uint mti;
    private readonly ulong[] mt = new ulong[N + 1];

    public MT19937(ulong seed = 5489) {
        mt[0] = seed;
        for (mti = 1; mti < N; mti++) {
            mt[mti] = mti + 0x5851F42D4C957F2D * (mt[mti - 1] ^ (mt[mti - 1] >> 62));
        }
    }

    /**
     * Generates a random number on [0, 2^64-1]-interval
     */
    public ulong NextUInt64() {
        ulong x;
        ulong[] mag01 = [ 0, MatrixA ];
        if (mti >= N) {
            int i;
            for (i = 0; i < N - M; i++) {
                x = (mt[i] & UpperMask) | (mt[i + 1] & LowerMask);
                mt[i] = mt[i + M] ^ (x >> 1) ^ mag01[x & 0x1UL];
            }
            for (; i < N - 1; i++) {
                x = (mt[i] & UpperMask) | (mt[i + 1] & LowerMask);
                mt[i] = mt[i - M] ^ (x >> 1) ^ mag01[x & 0x1UL];
            }
            x = (mt[N - 1] & UpperMask) | (mt[0] & LowerMask);
            mt[N - 1] = mt[M - 1] ^ (x >> 1) ^ mag01[x & 0x1UL];
            mti = 0;
        }
        x = mt[mti++];
        x ^= (x >> 29) & 0x5555555555555555;
        x ^= (x << 17) & 0x71D67FFFEDA60000;
        x ^= (x << 37) & 0xFFF7EEE000000000;
        x ^= (x >> 43);
        return x;
    }
}
