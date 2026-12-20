using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
	public class SimChip
	{
		// Constant for when the chip caching shouldn't happen -- simply because we lack type to store bigger values.
		// If a chip has a bigger pin than this, it will not be cached.
		public const int MAX_PIN_WIDTH_WHEN_CACHING = 16;

		// Constants, for when a chip should be cached. If a chip is purely combinational and has at most AUTO_CACHING number of input bits, it will always be cached.
		// Otherwise, a user can specifie a chip to be cached, if the chip is combinational and has at most USER_CACHING number of input bits.
		// If a chip has more than USER_CACHING input bits, it will never be cached. (This is, because memory requirements grow exponentially with number of input bits.)
		public const int MAX_NUM_INPUT_BITS_WHEN_AUTO_CACHING = 12;
		public const int MAX_NUM_INPUT_BITS_WHEN_USER_CACHING = 24;
		public const long MAX_SINGLE_LUT_BYTES = 128L * 1024 * 1024; // 128 MiB per chip LUT
		public const long MAX_TOTAL_LUT_BYTES = 256L * 1024 * 1024;  // 256 MiB total static LRU budget

		public enum LutCacheState : byte
		{
			Unchecked = 0,
			Uncacheable = 1,
			Cached = 2
		}

		public readonly struct FlatLUT
		{
			public readonly uint[] Data; // length = (1 << inputBits) * OutputPinCount
			public readonly int OutputPinCount;
			public long ByteSize => Data == null ? 0L : (long)Data.Length * sizeof(uint);

			public FlatLUT(uint[] data, int outputPinCount)
			{
				Data = data;
				OutputPinCount = outputPinCount;
			}
		}

		sealed class CacheEntry
		{
			public string Name;
			public bool IsCacheable;
			public FlatLUT Lut;
			public LinkedListNode<CacheEntry> LruNode;
		}

		public readonly ChipType ChipType;
		public readonly int ID;
		public readonly string Name;

		// Some builtin chips, such as RAM, require an internal state for memory
		// (can also be used for other arbitrary chip-specific data)
		public readonly uint[] InternalState = Array.Empty<uint>();
		public readonly bool IsBuiltin;
		public SimPin[] InputPins = Array.Empty<SimPin>();
		public int numConnectedInputs;
		public readonly bool canBeCached; // True, if the chip can be cached. copied from ChipDescription
		public bool shouldBeCached; // True, if the user specifically wanted this chip to be cached

		public int numInputsReady;
		public SimPin[] OutputPins = Array.Empty<SimPin>();
		public SimChip[] SubChips = Array.Empty<SimChip>();
		public bool SubChipsBuilt { get; private set; } = true;
		public bool isOnViewPath;
		static readonly object lazyExpandLock = new();

		// Thread-safe bounded LRU cache for combinational custom chips.
		static readonly object cacheLock = new();
		static int cacheEpoch;
		static long totalCachedLutBytes;
		static readonly Dictionary<string, CacheEntry> combinationalChipCaches = new(ChipDescription.NameComparer);
		static readonly LinkedList<CacheEntry> lutLru = new();

		LutCacheState lutState = LutCacheState.Unchecked;
		FlatLUT lut;

		// Variables for the creating cache info popup.
		public static bool isCreatingACache = false;
		public static string nameOfChipWhoseCacheIsBeingCreated;
		public static float cacheCreatingProgress;
		// If this is set to the current frame, all cache attempts will abort until the next frame.
		public static int disabledCacheFrame = -1;

		public static void ClearCombinationalCaches()
		{
			lock (cacheLock)
			{
				cacheEpoch++;
				combinationalChipCaches.Clear();
				lutLru.Clear();
				totalCachedLutBytes = 0;
			}
		}

		public static void InvalidateCombinationalCache(string chipName, IEnumerable<string> ancestorNames = null)
		{
			lock (cacheLock)
			{
				cacheEpoch++;
				RemoveCacheEntryLocked(chipName);
				if (ancestorNames != null)
				{
					foreach (string ancestor in ancestorNames)
					{
						RemoveCacheEntryLocked(ancestor);
					}
				}
			}
		}

		static void RemoveCacheEntryLocked(string name)
		{
			if (string.IsNullOrEmpty(name)) return;
			if (combinationalChipCaches.TryGetValue(name, out CacheEntry entry))
			{
				if (entry.LruNode != null)
				{
					lutLru.Remove(entry.LruNode);
					entry.LruNode = null;
					totalCachedLutBytes -= entry.Lut.ByteSize;
				}
				combinationalChipCaches.Remove(name);
			}
		}

		public static bool TryGetCachedLut(string name, out FlatLUT flatLut)
		{
			if (!string.IsNullOrEmpty(name))
			{
				lock (cacheLock)
				{
					if (combinationalChipCaches.TryGetValue(name, out CacheEntry entry) && entry.IsCacheable)
					{
						if (entry.LruNode != null)
						{
							lutLru.Remove(entry.LruNode);
							lutLru.AddFirst(entry.LruNode);
						}
						flatLut = entry.Lut;
						return true;
					}
				}
			}
			flatLut = default;
			return false;
		}

		internal static void TryGetCacheStatus(string name, out bool found, out bool isCacheable, out FlatLUT flatLut)
		{
			if (!string.IsNullOrEmpty(name))
			{
				lock (cacheLock)
				{
					if (combinationalChipCaches.TryGetValue(name, out CacheEntry entry))
					{
						found = true;
						isCacheable = entry.IsCacheable;
						if (entry.IsCacheable && entry.LruNode != null)
						{
							lutLru.Remove(entry.LruNode);
							lutLru.AddFirst(entry.LruNode);
						}
						flatLut = entry.IsCacheable ? entry.Lut : default;
						return;
					}
				}
			}
			found = false;
			isCacheable = false;
			flatLut = default;
		}

		public static bool TryEstimateLutByteSize(int inputBits, int outputPinCount, out long bytes)
		{
			bytes = 0;
			if (inputBits < 0 || inputBits > MAX_NUM_INPUT_BITS_WHEN_USER_CACHING || outputPinCount < 0)
				return false;
			long rows = 1L << inputBits;
			if (outputPinCount > 0 && rows > long.MaxValue / ((long)outputPinCount * sizeof(uint)))
				return false;
			bytes = rows * outputPinCount * sizeof(uint);
			return bytes <= MAX_SINGLE_LUT_BYTES;
		}

		public SimChip()
		{
			ID = -1;
		}

		public SimChip(ChipDescription desc, int id, uint[] internalState, SimChip[] subChips)
		{
			SubChips = subChips;
			ID = id;
			Name = desc.Name;
			ChipType = desc.ChipType;
			canBeCached = desc.CanBeCached;
			shouldBeCached = desc.ShouldBeCached;
			IsBuiltin = ChipType != ChipType.Custom;

			// ---- Create pins (don't allocate unnecessarily as very many sim chips maybe created!) ----
			if (desc.InputPins.Length > 0)
			{
				InputPins = new SimPin [desc.InputPins.Length];
				for (int i = 0; i < InputPins.Length; i++)
				{
					InputPins[i] = CreateSimPinFromDescription(desc.InputPins[i], true, this);
				}
			}

			if (desc.OutputPins.Length > 0)
			{
				OutputPins = new SimPin [desc.OutputPins.Length];
				for (int i = 0; i < OutputPins.Length; i++)
				{
					OutputPins[i] = CreateSimPinFromDescription(desc.OutputPins[i], false, this);
				}
			}

			// ---- Initialize internal state ----
			const int addressSize_8Bit = 256;

			if (ChipType is ChipType.DisplayRGB  || ChipType is ChipType.DisplayRGBTouch || ChipType is ChipType.DisplayRGB8BitColor || ChipType is ChipType.DisplayRGBTouch8BitColor)
			{
				// first 256 bits = display buffer, next 256 bits = back buffer, last bit = clock state (to allow edge-trigger behaviour)
				InternalState = new uint[addressSize_8Bit * 2 + 1];
			}
			else if (ChipType is ChipType.DisplayDot)
			{
				// first 256 bits = display buffer, next 256 bits = back buffer, last bit = clock state (to allow edge-trigger behaviour)
				InternalState = new uint[addressSize_8Bit * 2 + 1];
			}
			else if (ChipType is ChipType.dev_Ram_8Bit)
			{
				InternalState = new uint[addressSize_8Bit + 1]; // +1 for clock state (to allow edge-trigger behaviour)

				// Initialize memory contents to random state
				Span<byte> randomBytes = stackalloc byte[4];
				for (int i = 0; i < InternalState.Length - 1; i++)
				{
					Simulator.rng.NextBytes(randomBytes);
					InternalState[i] = BitConverter.ToUInt32(randomBytes) & 0x00FF00FF; // Limit to 8 first bits, otherwise the value is too big
				}
			}

			// Load in serialized persistent state (rom data, etc.)
			else if (internalState is { Length: > 0 })
			{
				InternalState = new uint[internalState.Length];
				UpdateInternalState(internalState);
			}

			// Ensure clickable displays drive a valid initial output even before they are rendered on screen.
			if (ChipType == ChipType.Toggle && OutputPins.Length > 0)
			{
				bool on = InternalState.Length > 0 && (InternalState[0] & 1u) == 1u;
				OutputPins[0].State.SmallSet(on ? Constants.LOGIC_HIGH : Constants.LOGIC_LOW);
			}
			else if (ChipType == ChipType.Button && OutputPins.Length > 0)
			{
				OutputPins[0].State.SmallSet(Constants.LOGIC_LOW);
			}
			else if ((ChipType == ChipType.DisplayRGBTouch || ChipType == ChipType.DisplayRGBTouch8BitColor) && OutputPins.Length >= 5)
			{
				OutputPins[3].State.SetShort(0);
				OutputPins[4].State.SmallSet(Constants.LOGIC_LOW);
			}
		}

		internal void MarkCollapsedWithLut(FlatLUT existingLut)
		{
			SubChips = Array.Empty<SimChip>();
			subChipByID = null;
			SubChipsBuilt = false;
			lut = existingLut;
			lutState = LutCacheState.Cached;
			for (int i = 0; i < InputPins.Length; i++)
			{
				InputPins[i].ConnectedTargetPins = Array.Empty<SimPin>();
			}
		}

		public void EnsureSubChipsBuilt(ChipLibrary library)
		{
			if (SubChipsBuilt || IsBuiltin || library == null) return;
			lock (lazyExpandLock)
			{
				if (SubChipsBuilt || IsBuiltin) return;
				if (!library.TryGetChipDescription(Name, out ChipDescription desc)) return;

				System.Threading.Interlocked.Increment(ref subChipVersion);
				for (int i = 0; i < InputPins.Length; i++)
				{
					InputPins[i].ConnectedTargetPins = Array.Empty<SimPin>();
				}
				for (int i = 0; i < OutputPins.Length; i++)
				{
					OutputPins[i].numInputConnections = 0;
				}

				SimChip[] rebuilt = Simulator.BuildSubChipsForExistingChip(this, desc, library);
				SubChips = rebuilt;
				subChipByID = null;
				Simulator.OrderSubChipsUnchecked(this);
				SubChipsBuilt = true;
				System.Threading.Interlocked.Increment(ref subChipVersion);
			}
		}

		public bool CanCache()
		{
			// We don't cache builtin chips.
			if (ChipType != ChipType.Custom)
				return false;
			if (!SubChipsBuilt)
				return lutState == LutCacheState.Cached;
			int inputBits = CalculateNumberOfInputBits();
			// Hard upper bound prevents catastrophic allocations or int shift wrap (>= 32 bits).
			if (inputBits > MAX_NUM_INPUT_BITS_WHEN_USER_CACHING)
				return false;
			// Chips with more input pins than this constant only cache if the
			// user requests that they do.
			if (inputBits > MAX_NUM_INPUT_BITS_WHEN_AUTO_CACHING && !shouldBeCached)
				return false;
			// Cached inputs and outputs are packed into 32-bit values (16 data + 16 tristate),
			// so pins wider than 16 bits cannot be represented accurately.
			if (CalculateBiggestPinWidth() > MAX_PIN_WIDTH_WHEN_CACHING)
				return false;
			if (!TryEstimateLutByteSize(inputBits, OutputPins.Length, out _))
				return false;

			return IsCombinational();
		}

		// Returns true, when this chip is purely combinational / stateless. This is the case, when the outputs of this chip depend entirely on the inputs and on nothing else.
		public bool IsCombinational()
		{
			return IsCombinational(new Dictionary<string, bool>(ChipDescription.NameComparer));
		}

		bool IsCombinational(Dictionary<string, bool> memo)
		{
			if (ChipType != ChipType.Custom)
				return canBeCached;

			bool hasName = !string.IsNullOrEmpty(Name);
			if (hasName && memo.TryGetValue(Name, out bool cached))
				return cached;

			// If any output pin has more than one driver, conflict resolution is randomized.
			for (int i = 0; i < OutputPins.Length; i++)
			{
				if (OutputPins[i].numInputConnections > 1)
				{
					if (hasName) memo[Name] = false;
					return false;
				}
			}

			// Chip isn't combinational if any subchip input pin has more than one driver.
			int subCount = SubChips.Length;
			for (int i = 0; i < subCount; i++)
			{
				SimPin[] pins = SubChips[i].InputPins;
				for (int j = 0; j < pins.Length; j++)
				{
					if (pins[j].numInputConnections > 1)
					{
						if (hasName) memo[Name] = false;
						return false;
					}
				}
			}

			// Can only be combinational if all subchips are combinational.
			for (int i = 0; i < subCount; i++)
			{
				if (!SubChips[i].IsCombinational(memo))
				{
					if (hasName) memo[Name] = false;
					return false;
				}
			}

			if (subCount == 0)
			{
				if (hasName) memo[Name] = true;
				return true;
			}

			// Check for loops in wiring using O(V + E) Kahn's topological sort keyed by SubChips index.
			Dictionary<int, int> idToIndex = subCount >= 16 ? new Dictionary<int, int>(subCount) : null;
			if (idToIndex != null)
			{
				for (int i = 0; i < subCount; i++)
				{
					idToIndex[SubChips[i].ID] = i;
				}
			}

			List<int>[] adj = new List<int>[subCount];
			int[] inDegree = new int[subCount];
			HashSet<int> seenEdges = new();

			for (int i = 0; i < subCount; i++)
			{
				SimChip chip = SubChips[i];
				seenEdges.Clear();
				SimPin[] outputs = chip.OutputPins;

				for (int o = 0; o < outputs.Length; o++)
				{
					SimPin[] targets = outputs[o].ConnectedTargetPins;
					for (int t = 0; t < targets.Length; t++)
					{
						SimChip targetChip = targets[t].parentChip;
						// Parent custom chip's own output pins have parentChip == this (and could collide by ID with a subchip).
						if (targetChip == null || ReferenceEquals(targetChip, this)) continue;
						if (ReferenceEquals(targetChip, chip))
						{
							if (hasName) memo[Name] = false;
							return false;
						}

						int targetIdx = -1;
						if (idToIndex != null)
						{
							if (!idToIndex.TryGetValue(targetChip.ID, out targetIdx)) continue;
						}
						else
						{
							for (int k = 0; k < subCount; k++)
							{
								if (ReferenceEquals(SubChips[k], targetChip))
								{
									targetIdx = k;
									break;
								}
							}
							if (targetIdx < 0) continue;
						}

						if (seenEdges.Add(targetIdx))
						{
							adj[i] ??= new List<int>(4);
							adj[i].Add(targetIdx);
							inDegree[targetIdx]++;
						}
					}
				}
			}

			Queue<int> zeroInDegree = new();
			for (int i = 0; i < subCount; i++)
			{
				if (inDegree[i] == 0) zeroInDegree.Enqueue(i);
			}

			int visitedCount = 0;
			while (zeroInDegree.Count > 0)
			{
				int idx = zeroInDegree.Dequeue();
				visitedCount++;
				List<int> neighbors = adj[idx];
				if (neighbors == null) continue;
				for (int n = 0; n < neighbors.Count; n++)
				{
					int next = neighbors[n];
					inDegree[next]--;
					if (inDegree[next] == 0) zeroInDegree.Enqueue(next);
				}
			}

			bool isAcyclic = visitedCount == subCount;
			if (hasName) memo[Name] = isAcyclic;
			return isAcyclic;
		}

		public int CalculateNumberOfInputBits()
		{
			int numberOfBits = 0;
			for (int i = 0; i < InputPins.Length; i++)
			{
				numberOfBits += InputPins[i].State.size;
			}
			return numberOfBits;
		}

		public int CalculateBiggestPinWidth()
		{
			int biggestPinWidth = 0;
			for (int i = 0; i < InputPins.Length; i++)
			{
				if (InputPins[i].State.size > biggestPinWidth)
					biggestPinWidth = InputPins[i].State.size;
			}
			for (int i = 0; i < OutputPins.Length; i++)
			{
				if (OutputPins[i].State.size > biggestPinWidth)
					biggestPinWidth = OutputPins[i].State.size;
			}
			return biggestPinWidth;
		}

		public void ResetReceivedFlagsOnThisChipsPins()
		{
			for (int i = 0; i < InputPins.Length; i++)
			{
				InputPins[i].numInputsReceivedThisFrame = 0;
			}
			for (int i = 0; i < OutputPins.Length; i++)
			{
				OutputPins[i].numInputsReceivedThisFrame = 0;
			}
		}

		public void ResetReceivedFlagsOnChildrensPins()
		{
			for (int i = 0; i < SubChips.Length; i++)
			{
				SubChips[i].ResetReceivedFlagsOnThisChipsPins();
			}
		}

		public void ResetReceivedFlagsOnAllPins()
		{
			ResetReceivedFlagsOnThisChipsPins();
			for (int i = 0; i < SubChips.Length; i++)
			{
				SubChips[i].ResetReceivedFlagsOnAllPins();
			}
		}

		public static void AbortCache()
		{
			disabledCacheFrame = Simulator.simulationFrame;
		}

		internal bool IsLutCached => lutState == LutCacheState.Cached;
		internal FlatLUT CurrentLut => lut;

		internal void EnsureLutLoaded()
		{
			if (lutState != LutCacheState.Unchecked) return;
			if (disabledCacheFrame == Simulator.simulationFrame) return;
			if (string.IsNullOrEmpty(Name))
			{
				lutState = LutCacheState.Uncacheable;
				return;
			}

			// Fast-path O(1) lookup before walking SubChips.
			lock (cacheLock)
			{
				if (combinationalChipCaches.TryGetValue(Name, out CacheEntry existing))
				{
					if (existing.LruNode != null)
					{
						lutLru.Remove(existing.LruNode);
						lutLru.AddFirst(existing.LruNode);
					}
					if (existing.IsCacheable)
					{
						lut = existing.Lut;
						lutState = LutCacheState.Cached;
					}
					else
					{
						lutState = LutCacheState.Uncacheable;
					}
					return;
				}
			}

			int startEpoch = System.Threading.Volatile.Read(ref cacheEpoch);

			if (!CanCache())
			{
				lutState = LutCacheState.Uncacheable;
				lock (cacheLock)
				{
					if (cacheEpoch == startEpoch)
					{
						RemoveCacheEntryLocked(Name);
						combinationalChipCaches[Name] = new CacheEntry { Name = Name, IsCacheable = false };
					}
				}
				return;
			}

			if (disabledCacheFrame == Simulator.simulationFrame) return;

			// Warm direct custom children before setting isCreatingACache so nested calls cannot clobber the flag.
			for (int i = 0; i < SubChips.Length; i++)
			{
				if (!SubChips[i].IsBuiltin)
				{
					SubChips[i].EnsureLutLoaded();
					if (disabledCacheFrame == Simulator.simulationFrame) return;
				}
			}

			int inputBits = CalculateNumberOfInputBits();
			int numInputs = 1 << inputBits;
			int numOutputs = OutputPins.Length;
			uint[] data = numOutputs == 0 ? Array.Empty<uint>() : new uint[numInputs * numOutputs];

			nameOfChipWhoseCacheIsBeingCreated = Name;
			cacheCreatingProgress = 0;
			isCreatingACache = true;

			uint[] bufferedInput = new uint[InputPins.Length];
			for (int i = 0; i < bufferedInput.Length; i++)
			{
				bufferedInput[i] = InputPins[i].State.GetShort();
			}

			try
			{
				for (int input = 0; input < numInputs; input++)
				{
					ResetReceivedFlagsOnThisChipsPins();
					int tempInput = input;
					for (int i = 0; i < InputPins.Length; i++)
					{
						int pinSize = InputPins[i].State.size;
						uint mask = (1u << pinSize) - 1u;
						InputPins[i].State.SetShort((uint)tempInput & mask);
						tempInput >>= pinSize;
					}

					Simulator.StepChip(this);

					int rowOffset = input * numOutputs;
					for (int i = 0; i < numOutputs; i++)
					{
						data[rowOffset + i] = OutputPins[i].State.GetShort();
					}

					if ((input & 255) == 0)
					{
						cacheCreatingProgress = (float)input / numInputs;
					}
					if (disabledCacheFrame == Simulator.simulationFrame)
						return;
				}
			}
			finally
			{
				ResetReceivedFlagsOnAllPins();
				for (int i = 0; i < bufferedInput.Length; i++)
				{
					InputPins[i].State.SetShort(bufferedInput[i]);
				}
				isCreatingACache = false;
			}

			FlatLUT flat = new(data, numOutputs);
			lock (cacheLock)
			{
				if (cacheEpoch != startEpoch) return;

				RemoveCacheEntryLocked(Name);
				while (totalCachedLutBytes + flat.ByteSize > MAX_TOTAL_LUT_BYTES && lutLru.Count > 0)
				{
					LinkedListNode<CacheEntry> tail = lutLru.Last;
					CacheEntry evicted = tail.Value;
					lutLru.RemoveLast();
					evicted.LruNode = null;
					totalCachedLutBytes -= evicted.Lut.ByteSize;
					combinationalChipCaches.Remove(evicted.Name);
				}

				CacheEntry newEntry = new() { Name = Name, IsCacheable = true, Lut = flat };
				if (flat.ByteSize > 0)
				{
					newEntry.LruNode = lutLru.AddFirst(newEntry);
					totalCachedLutBytes += flat.ByteSize;
				}
				combinationalChipCaches[Name] = newEntry;
				lut = flat;
				lutState = LutCacheState.Cached;
			}
		}

		public bool TryProcessingFromCache()
		{
			if (lutState == LutCacheState.Unchecked)
			{
				EnsureLutLoaded();
				if (lutState != LutCacheState.Cached) return false;
			}
			else if (lutState == LutCacheState.Uncacheable)
			{
				return false;
			}

			int input = 0;
			for (int i = InputPins.Length - 1; i >= 0; i--)
			{
				uint raw = InputPins[i].State.GetShort();
				// Tri-stated inputs are not stored in the LUT.
				if ((raw >> 16) != 0)
				{
					if (!SubChipsBuilt) EnsureSubChipsBuilt(Simulator.activeLibrary);
					return false;
				}
				int pinSize = InputPins[i].State.size;
				input = (input << pinSize) | (int)(raw & BitArrayHelper.PreComputedSHORTMasks[pinSize]);
			}

			int numOutputs = lut.OutputPinCount;
			int rowOffset = input * numOutputs;
			uint[] data = lut.Data;
			for (int i = 0; i < numOutputs; i++)
			{
				OutputPins[i].State.SetShort(data[rowOffset + i]);
			}
			return true;
		}

		public void UpdateInternalState(uint[] source) => Array.Copy(source, InternalState, InternalState.Length);


		public void Sim_PropagateInputs()
		{
			int length = InputPins.Length;

			for (int i = 0; i < length; i++)
			{
				InputPins[i].PropagateSignal();
			}
		}

		public void Sim_PropagateOutputs()
		{
			int length = OutputPins.Length;

			for (int i = 0; i < length; i++)
			{
				OutputPins[i].PropagateSignal();
			}

			numInputsReady = 0; // Reset for next frame
		}

		public bool Sim_IsReady() => numInputsReady == numConnectedInputs;
		
		const int SubChipLookupDictThreshold = 8;
		Dictionary<int, SimChip> subChipByID;
		int subChipVersion;

		public (bool success, SimChip chip) TryGetSubChipFromID(int id)
		{
			SimChip[] snapshot = SubChips;
			if (snapshot.Length < SubChipLookupDictThreshold)
			{
				for (int i = 0; i < snapshot.Length; i++)
				{
					SimChip s = snapshot[i];
					if (s != null && s.ID == id)
						return (true, s);
				}
				return (false, null);
			}

			Dictionary<int, SimChip> dict = subChipByID;
			if (dict == null)
			{
				int vBefore = System.Threading.Volatile.Read(ref subChipVersion);
				dict = new Dictionary<int, SimChip>(snapshot.Length);
				for (int i = 0; i < snapshot.Length; i++)
				{
					SimChip s = snapshot[i];
					if (s != null) dict[s.ID] = s;
				}
				if (System.Threading.Volatile.Read(ref subChipVersion) == vBefore)
				{
					subChipByID = dict;
				}
			}

			if (dict.TryGetValue(id, out SimChip found))
				return (true, found);
			return (false, null);
		}

		public SimChip GetSubChipFromID(int id)
		{
			(bool success, SimChip chip) = TryGetSubChipFromID(id);
			if (success) return chip;

			throw new Exception("Failed to find subchip with id " + id);
		}

		public bool TryGetSimPinFromAddressWithChip(PinAddress address, out SimPin foundPin, out SimChip foundChip)
		{
			(bool foundSub, SimChip sub) = TryGetSubChipFromID(address.PinOwnerID);
			if (foundSub)
			{
				for (int i = 0; i < sub.InputPins.Length; i++)
				{
					if (sub.InputPins[i].ID == address.PinID)
					{
						foundPin = sub.InputPins[i];
						foundChip = sub;
						return true;
					}
				}
				for (int i = 0; i < sub.OutputPins.Length; i++)
				{
					if (sub.OutputPins[i].ID == address.PinID)
					{
						foundPin = sub.OutputPins[i];
						foundChip = sub;
						return true;
					}
				}
			}

			for (int i = 0; i < InputPins.Length; i++)
			{
				if (InputPins[i].ID == address.PinOwnerID)
				{
					foundPin = InputPins[i];
					foundChip = null;
					return true;
				}
			}

			for (int i = 0; i < OutputPins.Length; i++)
			{
				if (OutputPins[i].ID == address.PinOwnerID)
				{
					foundPin = OutputPins[i];
					foundChip = null;
					return true;
				}
			}

			foundPin = null;
			foundChip = null;
			return false;
		}

		public bool TryGetSimPinFromAddress(PinAddress address, out SimPin foundPin)
		{
			return TryGetSimPinFromAddressWithChip(address, out foundPin, out _);
		}

		public (SimPin pin, SimChip chip) GetSimPinFromAddressWithChip(PinAddress address)
		{
			if (TryGetSimPinFromAddressWithChip(address, out SimPin pin, out SimChip chip))
				return (pin, chip);

			throw new Exception("Failed to find pin with address: " + address.PinID + ", " + address.PinOwnerID);
		}

		public SimPin GetSimPinFromAddress(PinAddress address)
		{
			if (TryGetSimPinFromAddress(address, out SimPin pin))
				return pin;

			throw new Exception("Failed to find pin with address: " + address.PinID + ", " + address.PinOwnerID);
		}


		public void RemoveSubChip(int id)
		{
			System.Threading.Interlocked.Increment(ref subChipVersion);
			SubChips = SubChips.Where(s => s.ID != id).ToArray();
			subChipByID = null;
			System.Threading.Interlocked.Increment(ref subChipVersion);
		}


		public void AddPin(SimPin pin, bool isInput)
		{
			if (isInput)
			{
				Array.Resize(ref InputPins, InputPins.Length + 1);
				InputPins[^1] = pin;
			}
			else
			{
				Array.Resize(ref OutputPins, OutputPins.Length + 1);
				OutputPins[^1] = pin;
			}
		}

		static SimPin CreateSimPinFromDescription(PinDescription desc, bool isInput, SimChip parent) => new(desc.ID, isInput, parent, desc.BitCount);

		public void RemovePin(int removePinID)
		{
			InputPins = InputPins.Where(p => p.ID != removePinID).ToArray();
			OutputPins = OutputPins.Where(p => p.ID != removePinID).ToArray();
		}

		public void AddSubChip(SimChip subChip)
		{
			System.Threading.Interlocked.Increment(ref subChipVersion);
			Array.Resize(ref SubChips, SubChips.Length + 1);
			SubChips[^1] = subChip;
			subChipByID = null;
			System.Threading.Interlocked.Increment(ref subChipVersion);
		}

		public void AddConnection(PinAddress sourcePinAddress, PinAddress targetPinAddress)
		{
			try
			{
				SimPin sourcePin = GetSimPinFromAddress(sourcePinAddress);
				(SimPin targetPin, SimChip targetChip) = GetSimPinFromAddressWithChip(targetPinAddress);


				Array.Resize(ref sourcePin.ConnectedTargetPins, sourcePin.ConnectedTargetPins.Length + 1);
				sourcePin.ConnectedTargetPins[^1] = targetPin;
				targetPin.numInputConnections++;
				if (targetPin.numInputConnections == 1 && targetChip != null) targetChip.numConnectedInputs++;
			}
			catch (Exception)
			{
				// Can fail to find pin if player has edited an existing chip to remove the pin, and then a chip is opened which uses the old version of that modified chip.
				// In that case we just ignore the failure and no connection is made.
			}
		}

		public void RemoveConnection(PinAddress sourcePinAddress, PinAddress targetPinAddress)
		{
			SimPin sourcePin = GetSimPinFromAddress(sourcePinAddress);
			(SimPin removeTargetPin, SimChip targetChip) = GetSimPinFromAddressWithChip(targetPinAddress);

			// Remove first matching connection
			for (int i = 0; i < sourcePin.ConnectedTargetPins.Length; i++)
			{
				if (sourcePin.ConnectedTargetPins[i] == removeTargetPin)
				{
					SimPin[] newArray = new SimPin[sourcePin.ConnectedTargetPins.Length - 1];
					Array.Copy(sourcePin.ConnectedTargetPins, 0, newArray, 0, i);
					Array.Copy(sourcePin.ConnectedTargetPins, i + 1, newArray, i, sourcePin.ConnectedTargetPins.Length - i - 1);
					sourcePin.ConnectedTargetPins = newArray;

					removeTargetPin.numInputConnections -= 1;
					if (removeTargetPin.numInputConnections == 0)
					{
						removeTargetPin.State.SetAllDisconnected();
						removeTargetPin.latestSourceID = -1;
						removeTargetPin.latestSourceParentChipID = -1;
						if (targetChip != null) removeTargetPin.parentChip.numConnectedInputs--;
					}

					break;
				}
			}
		}
	}
}