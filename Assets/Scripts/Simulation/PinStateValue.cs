using System;
using System.Collections.Specialized;
using DLS.Description;

namespace DLS.Simulation
{
    public struct PinStateValue
    {
        public const uint LOGIC_LOW = 0;
        public const uint LOGIC_HIGH = 1;
        public const uint LOGIC_DISCONNECTED = 2;

        public uint a; // If bitcount <= 16 : use only this -- FASTEST

        public BitVector32 b; // If 16 < bitcount <= 32 : use this too -- medium
        public ulong[] BigWords; // If bitcount > 32 : [0..words-1] = values, [words..2*words-1] = tristates
        public int size;

        public static int WordCount(int bitCount) => (bitCount + 63) >> 6;

        static ulong LastWordMask(int bitCount)
        {
            int rem = bitCount & 63;
            return rem == 0 ? ulong.MaxValue : (1UL << rem) - 1UL;
        }

        public void EnsureBigWords()
        {
            int needed = WordCount(size) * 2;
            if (BigWords == null || BigWords.Length != needed)
            {
                BigWords = new ulong[needed];
            }
        }

        public void MakeFromPinBitCount(PinBitCount pinBitCount)
        {
            size = pinBitCount.BitCount;
            if (size <= 16)
            {
                a = 0;
            }
            else if (size <= 32)
            {
                a = 0;
                b = new BitVector32(0);
            }
            else
            {
                EnsureBigWords();
                Array.Clear(BigWords, 0, BigWords.Length);
            }
        }

        public void MakeFromAnother(in PinStateValue source)
        {
            CopyFrom(in source);
        }

        public void MakeFromValueAndFlags(PinBitCount pinBitCount, uint values, uint flags)
        {
            size = pinBitCount.BitCount;

            if (size <= 16)
            {
                SetShortTristateAndValue((ushort)flags, (ushort)values);
            }
            else if (size <= 32)
            {
                SetMedium(values, flags);
            }
            else
            {
                throw new Exception("ArgumentsException : PinBitCount should be smaller or equal to 32 bits for this operation.");
            }
        }

        public bool SmallHigh()
        {
            return (a & 1) == 1;
        }

        public void SetAllDisconnected()
        {
            if (size <= 16)
            {
                a = 0xFFFF0000;
                return;
            }
            if (size <= 32)
            {
                a = 0;
                b = new BitVector32(-1);
                return;
            }

            EnsureBigWords();
            int words = WordCount(size);
            Array.Clear(BigWords, 0, words);
            for (int w = 0; w < words - 1; w++)
            {
                BigWords[words + w] = ulong.MaxValue;
            }
            BigWords[words + words - 1] = LastWordMask(size);
        }

        public void SmallSet(uint value)
        {
            a = value;
        }

        public void SmallToggle()
        {
            a ^= 1;
        }

        public bool FirstBitHigh()
        {
            if (size <= 32) return (a & 1) == 1;
            return BigWords != null && (BigWords[0] & 1UL) != 0;
        }

        public void ToggleBit(int index)
        {
            if (size == 1) SmallToggle();
            else if (size <= 32) a ^= (uint)(1 << index);
            else BigWords[index >> 6] ^= 1UL << (index & 63);
        }

        public void SetFirstBit(bool firstBit)
        {
            if (size == 1) SmallSet((uint)(firstBit ? 1 : 0));
            else if (size <= 32) a = firstBit ? a | 1u : a & ~1u;
            else if (firstBit) BigWords[0] |= 1UL;
            else BigWords[0] &= ~1UL;
        }

        public void SetShortValue(ushort value)
        {
            a = value | (a & 0xFFFF0000);
        }

        public void SetShortTristateAndValue(ushort tristate, ushort value)
        {
            a = (uint)(value | (tristate << 16));
        }

        public void SetMediumValue(uint value)
        {
            a = value;
        }

        public void SetShort(uint valueAndFlags)
        {
            a = valueAndFlags;
        }

        public void SetMedium(uint value, uint tristateFlags)
        {
            a = value;
            b = new BitVector32((int)tristateFlags);
        }

        public uint GetShortValues() => a & 0xFFFF;
        public uint GetShort() => a;
        public uint GetMediumValues() => a;
        public uint GetShortTristate() => (a & 0xFFFF0000) >> 16;
        public uint GetMediumTristate() => (uint)b.Data;

        public uint GetValue()
        {
            if (size <= 16) return GetShortValues();
            if (size <= 32) return GetMediumValues();
            return BigWords == null ? 0u : (uint)BigWords[0];
        }

        public ushort GetSmallTristatedValue()
        {
            return (ushort)((a & 1) | (((a >> 16) & 1) << 1));
        }

        public ushort GetTristatedValue(int index)
        {
            if (size == 1) return GetSmallTristatedValue();
            if (size <= 16) return GetShortBitTristatedValue(index);
            if (size <= 32) return GetMediumBitTristatedValue(index);
            return GetBigBitTristatedValue(index);
        }

        ushort GetShortBitTristatedValue(int index)
        {
            return (ushort)(((GetShortValues() >> index) & 1) | (((GetShortTristate() >> index) & 1) << 1));
        }

        ushort GetMediumBitTristatedValue(int index)
        {
            return (ushort)(((a >> index) & 1) | (((GetMediumTristate() >> index) & 1) << 1));
        }

        ushort GetBigBitTristatedValue(int index)
        {
            int w = index >> 6;
            ulong bit = 1UL << (index & 63);
            if ((BigWords[w] & bit) != 0) return (ushort)LOGIC_HIGH;
            if ((BigWords[WordCount(size) + w] & bit) != 0) return (ushort)LOGIC_DISCONNECTED;
            return (ushort)LOGIC_LOW;
        }

        public uint GetTristatedFlags()
        {
            if (size <= 16) return a & 0xFFFF0000;
            if (size <= 32) return (uint)b.Data;
            return BigWords == null ? 0u : (uint)BigWords[WordCount(size)];
        }

        public void CopyFrom(in PinStateValue pinStateValue)
        {
            size = pinStateValue.size;
            if (size <= 16)
            {
                a = pinStateValue.a;
            }
            else if (size <= 32)
            {
                a = pinStateValue.a;
                b = pinStateValue.b;
            }
            else
            {
                BigCopyFrom(in pinStateValue);
            }
        }

        void BigCopyFrom(in PinStateValue pinStateValue)
        {
            EnsureBigWords();
            if (pinStateValue.BigWords == null)
            {
                Array.Clear(BigWords, 0, BigWords.Length);
                return;
            }
            if (ReferenceEquals(BigWords, pinStateValue.BigWords)) return;
            Array.Copy(pinStateValue.BigWords, 0, BigWords, 0, WordCount(size) * 2);
        }

        public uint OR(in PinStateValue pinStateValue)
        {
            if (size == 1) return pinStateValue.a | a;
            if (size <= 16) return pinStateValue.GetShortValues() | GetShortValues();
            if (size <= 32) return pinStateValue.GetMediumValues() | GetMediumValues();
            return 0;
        }

        public void SetAsOr(in PinStateValue pinStateValue)
        {
            if (size == 1) a |= pinStateValue.a;
            else if (size <= 16) SetShortValue((ushort)(GetShortValues() | pinStateValue.GetShortValues()));
            else if (size <= 32) SetMediumValue(a | pinStateValue.GetMediumValues());
            else
            {
                int words = WordCount(size);
                for (int w = 0; w < words; w++) BigWords[w] |= pinStateValue.BigWords[w];
            }
        }

        public void SetAsAnd(in PinStateValue pinStateValue)
        {
            if (size == 1) a &= pinStateValue.a;
            else if (size <= 16) SetShortValue((ushort)(a & pinStateValue.GetShortValues()));
            else if (size <= 32) SetMediumValue(a & pinStateValue.GetMediumValues());
            else
            {
                int words = WordCount(size);
                for (int w = 0; w < words; w++) BigWords[w] &= pinStateValue.BigWords[w];
            }
        }

        public bool HandleConflictShort(in PinStateValue other)
        {
            uint OR = a | other.a;
            uint AND = a & other.a;
            ushort bitsNew = (ushort)(Simulator.RandomBool() ? OR : AND);

            ushort mask = (ushort)(OR >> 16); // tristate flags
            bitsNew = (ushort)((bitsNew & ~mask) | ((ushort)OR & mask)); // can always accept input for tristated bits

            ushort tristateNew = (ushort)(AND >> 16);
            uint stateNew = (uint)(bitsNew | (tristateNew << 16));
            bool set = stateNew != a;

            SetShortTristateAndValue(tristateNew, bitsNew);
            return set;
        }

        public bool HandleConflictMedium(in PinStateValue other)
        {
            uint orA = a | other.a;
            uint orB = (uint)(b.Data | other.b.Data);
            uint andA = a & other.a;
            uint andB = (uint)(b.Data & other.b.Data);
            uint bitsNew = Simulator.RandomBool() ? orA : andA;

            bitsNew = (bitsNew & ~orB) | (orA & orB);
            uint tristateNew = andB;
            bool set = bitsNew != a || tristateNew != (uint)b.Data;

            a = bitsNew;
            b = new BitVector32((int)tristateNew);
            return set;
        }

        public bool HandleConflictBig(in PinStateValue other)
        {
            bool pickOr = Simulator.RandomBool();
            int words = WordCount(size);
            bool changed = false;

            for (int w = 0; w < words; w++)
            {
                ulong v0 = BigWords[w];
                ulong t0 = BigWords[words + w];
                ulong v1 = other.BigWords[w];
                ulong t1 = other.BigWords[words + w];

                ulong orV = v0 | v1;
                ulong orT = t0 | t1;
                ulong andV = v0 & v1;
                ulong andT = t0 & t1;

                ulong newV = pickOr ? orV : andV;
                newV = (newV & ~orT) | (orV & orT);
                ulong newT = andT;

                if (newV != v0 || newT != t0) changed = true;
                BigWords[w] = newV;
                BigWords[words + w] = newT;
            }

            return changed;
        }

        public bool HandleConflicts(in PinStateValue other)
        {
            if (size <= 16) return HandleConflictShort(in other);
            if (size <= 32) return HandleConflictMedium(in other);
            return HandleConflictBig(in other);
        }

        public void HandleShortSplit(ref SimPin[] targets)
        {
            int targetSize = targets[0].State.size;
            uint fullMask = BitArrayHelper.PreComputedUINTMasks[targetSize];
            int offset = targets.Length - 1;

            for (int i = 0; i < targets.Length; i++)
            {
                targets[offset - i].State.a = (a >> (i * targetSize)) & fullMask;
            }
        }

        public void HandleMediumSplit(ref SimPin[] targets)
        {
            int targetSize = targets[0].State.size;
            uint mask = BitArrayHelper.PreComputedSHORTMasks[targetSize];
            int offset = targets.Length - 1;

            for (int i = 0; i < targets.Length; i++)
            {
                int off = i * targetSize;
                targets[offset - i].State.a = (uint)(((a >> off) & mask) | (((b.Data >> off) & mask) << 16));
            }
        }

        public void HandleBigSplit(ref SimPin[] targets)
        {
            int srcWords = WordCount(size);
            int targetSize = targets[0].State.size;

            if (targetSize <= 16)
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    int bitOff = i * targetSize;
                    ulong v = BitArrayHelper.ReadBits(BigWords, 0, bitOff, targetSize);
                    ulong t = BitArrayHelper.ReadBits(BigWords, srcWords, bitOff, targetSize);
                    targets[^(i + 1)].State.a = (uint)(v | (t << 16));
                }
            }
            else if (targetSize <= 32)
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    int bitOff = i * targetSize;
                    uint v = (uint)BitArrayHelper.ReadBits(BigWords, 0, bitOff, targetSize);
                    uint t = (uint)BitArrayHelper.ReadBits(BigWords, srcWords, bitOff, targetSize);
                    targets[^(i + 1)].State.a = v;
                    targets[^(i + 1)].State.b = new BitVector32((int)t);
                }
            }
            else
            {
                int dstWords = WordCount(targetSize);
                for (int i = 0; i < targets.Length; i++)
                {
                    int bitOff = i * targetSize;
                    ref PinStateValue dst = ref targets[^(i + 1)].State;
                    dst.EnsureBigWords();
                    Array.Clear(dst.BigWords, 0, dst.BigWords.Length);
                    BitArrayHelper.CopyBits(BigWords, 0, bitOff, dst.BigWords, 0, 0, targetSize);
                    BitArrayHelper.CopyBits(BigWords, srcWords, bitOff, dst.BigWords, dstWords, 0, targetSize);
                }
            }
        }

        public void HandleSplit(ref SimPin[] targets)
        {
            if (size <= 16) HandleShortSplit(ref targets);
            else if (size <= 32) HandleMediumSplit(ref targets);
            else HandleBigSplit(ref targets);
        }

        public void HandleShortMerge(SimPin[] sources)
        {
            int sourceSize = sources[0].State.size;
            uint fullMask = BitArrayHelper.PreComputedUINTMasks[sourceSize];
            int offset = sources.Length - 1;

            a = sources[offset].State.a & fullMask;
            for (int i = 1; i < sources.Length; i++)
            {
                a |= (sources[offset - i].State.a & fullMask) << (i * sourceSize);
            }
        }

        public void HandleMediumMerge(SimPin[] sources)
        {
            int sourceSize = sources[0].State.size;
            uint mask = BitArrayHelper.PreComputedSHORTMasks[sourceSize];
            int offset = sources.Length - 1;

            a = sources[offset].State.a & mask;
            int tri = (int)((sources[offset].State.a >> 16) & mask);

            for (int i = 1; i < sources.Length; i++)
            {
                int shift = i * sourceSize;
                uint sourceState = sources[offset - i].State.a;
                a |= (sourceState & mask) << shift;
                tri |= (int)((sourceState >> 16) & mask) << shift;
            }

            b = new BitVector32(tri);
        }

        public void HandleBigMerge(SimPin[] sources)
        {
            int sourceSize = sources[0].State.size;
            EnsureBigWords();
            Array.Clear(BigWords, 0, BigWords.Length);
            int dstWords = WordCount(size);

            if (sourceSize <= 16)
            {
                uint mask = BitArrayHelper.PreComputedSHORTMasks[sourceSize];
                for (int i = 0; i < sources.Length; i++)
                {
                    int bitOff = i * sourceSize;
                    uint sourceState = sources[^(i + 1)].State.a;
                    BitArrayHelper.WriteBits(BigWords, 0, bitOff, sourceSize, sourceState & mask);
                    BitArrayHelper.WriteBits(BigWords, dstWords, bitOff, sourceSize, (sourceState >> 16) & mask);
                }
            }
            else if (sourceSize <= 32)
            {
                for (int i = 0; i < sources.Length; i++)
                {
                    int bitOff = i * sourceSize;
                    ref PinStateValue src = ref sources[^(i + 1)].State;
                    BitArrayHelper.WriteBits(BigWords, 0, bitOff, sourceSize, src.a);
                    BitArrayHelper.WriteBits(BigWords, dstWords, bitOff, sourceSize, (uint)src.b.Data);
                }
            }
            else
            {
                int srcWords = WordCount(sourceSize);
                for (int i = 0; i < sources.Length; i++)
                {
                    int bitOff = i * sourceSize;
                    ref PinStateValue src = ref sources[^(i + 1)].State;
                    BitArrayHelper.CopyBits(src.BigWords, 0, 0, BigWords, 0, bitOff, sourceSize);
                    BitArrayHelper.CopyBits(src.BigWords, srcWords, 0, BigWords, dstWords, bitOff, sourceSize);
                }
            }
        }

        public void HandleMerge(SimPin[] sources)
        {
            if (size <= 16) HandleShortMerge(sources);
            else if (size <= 32) HandleMediumMerge(sources);
            else HandleBigMerge(sources);
        }

        public bool IsValueBiggerThanInt()
        {
            if (size <= 32 || BigWords == null) return false;
            if ((BigWords[0] >> 32) != 0) return true;
            int words = WordCount(size);
            for (int w = 1; w < words; w++)
            {
                if (BigWords[w] != 0) return true;
            }
            return false;
        }
    }
}