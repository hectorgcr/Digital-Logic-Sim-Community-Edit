using System;
using System.Collections;
using System.Diagnostics;
using UnityEngine;

namespace DLS.Simulation
{
	// Helper class for dealing with pin state.
	// Pin state is stored as a uint32, with format:
	// Tristate flags (most significant 16 bits) | Bit states (least significant 16 bits)
	public static class BitArrayHelper
	{
        public static uint[] PreComputedUINTMasks = {
            0b0000_0000_0000_0000__0000_0000_0000_0000,

            0b0000_0000_0000_0001__0000_0000_0000_0001,
            0b0000_0000_0000_0011__0000_0000_0000_0011,
            0b0000_0000_0000_0111__0000_0000_0000_0111,
            0b0000_0000_0000_1111__0000_0000_0000_1111,

            0b0000_0000_0001_1111__0000_0000_0001_1111,
            0b0000_0000_0011_1111__0000_0000_0011_1111,
            0b0000_0000_0111_1111__0000_0000_0111_1111,
            0b0000_0000_1111_1111__0000_0000_1111_1111,

            0b0000_0001_1111_1111__0000_0001_1111_1111,
            0b0000_0011_1111_1111__0000_0011_1111_1111,
            0b0000_0111_1111_1111__0000_0111_1111_1111,
            0b0000_1111_1111_1111__0000_1111_1111_1111,

            0b0001_1111_1111_1111__0001_1111_1111_1111,
            0b0011_1111_1111_1111__0011_1111_1111_1111,
            0b0111_1111_1111_1111__0111_1111_1111_1111,
            0b1111_1111_1111_1111__1111_1111_1111_1111,
        };

        public static ushort[] PreComputedSHORTMasks = {
            0000_0000_0000_0000,

            0b0000_0000_0000_0001,
            0b0000_0000_0000_0011,
            0b0000_0000_0000_0111,
            0b0000_0000_0000_1111,

            0b0000_0000_0001_1111,
            0b0000_0000_0011_1111,
            0b0000_0000_0111_1111,
            0b0000_0000_1111_1111,

            0b0000_0001_1111_1111,
            0b0000_0011_1111_1111,
            0b0000_0111_1111_1111,
            0b0000_1111_1111_1111,

            0b0001_1111_1111_1111,
            0b0011_1111_1111_1111,
            0b0111_1111_1111_1111,
            0b1111_1111_1111_1111,
        };

        public static int[] PreComputedINTMasks = {
            0000_0000_0000_0000,

            0b0000_0000_0000_0001,
            0b0000_0000_0000_0011,
            0b0000_0000_0000_0111,
            0b0000_0000_0000_1111,

            0b0000_0000_0001_1111,
            0b0000_0000_0011_1111,
            0b0000_0000_0111_1111,
            0b0000_0000_1111_1111,

            0b0000_0001_1111_1111,
            0b0000_0011_1111_1111,
            0b0000_0111_1111_1111,
            0b0000_1111_1111_1111,

            0b0001_1111_1111_1111,
            0b0011_1111_1111_1111,
            0b0111_1111_1111_1111,
            0b1111_1111_1111_1111,
        };


        public static ulong ReadBits(ulong[] words, int wordOffset, int bitIndex, int bitCount)
        {
            int w = wordOffset + (bitIndex >> 6);
            int shift = bitIndex & 63;
            ulong val = words[w] >> shift;
            if (shift + bitCount > 64)
            {
                val |= words[w + 1] << (64 - shift);
            }
            ulong mask = bitCount == 64 ? ulong.MaxValue : (1UL << bitCount) - 1UL;
            return val & mask;
        }

        // Assumes destination bits in [bitIndex, bitIndex + bitCount) are already zeroed.
        public static void WriteBits(ulong[] words, int wordOffset, int bitIndex, int bitCount, ulong value)
        {
            ulong mask = bitCount == 64 ? ulong.MaxValue : (1UL << bitCount) - 1UL;
            ulong masked = value & mask;
            int w = wordOffset + (bitIndex >> 6);
            int shift = bitIndex & 63;
            words[w] |= masked << shift;
            if (shift + bitCount > 64)
            {
                words[w + 1] |= masked >> (64 - shift);
            }
        }

        // Assumes destination bits in [dstBitIndex, dstBitIndex + bitCount) are already zeroed.
        public static void CopyBits(ulong[] src, int srcWordOffset, int srcBitIndex, ulong[] dst, int dstWordOffset, int dstBitIndex, int bitCount)
        {
            if (((srcBitIndex | dstBitIndex | bitCount) & 63) == 0)
            {
                Array.Copy(src, srcWordOffset + (srcBitIndex >> 6), dst, dstWordOffset + (dstBitIndex >> 6), bitCount >> 6);
                return;
            }

            int remaining = bitCount;
            int sBit = srcBitIndex;
            int dBit = dstBitIndex;
            while (remaining > 0)
            {
                int chunk = remaining > 64 ? 64 : remaining;
                ulong bits = ReadBits(src, srcWordOffset, sBit, chunk);
                WriteBits(dst, dstWordOffset, dBit, chunk, bits);
                sBit += chunk;
                dBit += chunk;
                remaining -= chunk;
            }
        }
	}
}