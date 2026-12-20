using System;
using System.Collections.Generic;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
	public enum CompiledOp : byte
	{
		Copy = 0,
		Conflict = 1,
		Nand = 2,
		TriStateBuffer = 3,
		Clock = 4,
		Pulse = 5,
		Detector = 6,
		Ram8Bit = 7,
		Rom256x16 = 8,
		Eeprom256x16 = 9,
		DisplayRGB = 10,
		DisplayRGB8BitColor = 11,
		DisplayRGBTouch = 12,
		DisplayRGBTouch8BitColor = 13,
		DisplayDot = 14,
		Merge = 15,
		Split = 16,
		Key = 17,
		Button = 18,
		Toggle = 19,
		Constant8Bit = 20,
		Buzzer = 21,
		RTC = 22,
		SPS = 23,
		Lut = 24,
	}

	/// <summary>
	/// Flat Struct-of-Arrays (SoA) simulation engine compiled from ChipDescription + ChipLibrary.
	/// Safe C# only (no unsafe code, no extra packages). Designed to keep memory compact under Boehm GC.
	/// </summary>
	public sealed class CompiledSim
	{
		// ---- Pins (only root input pins, node output pins, and per-width disconnected sentinels) ----
		public uint[] PinA;
		public uint[] PinB; // 17..32 bits: tristate flags; >32 bits: base word index in WideWords
		public ushort[] PinWidth;

		// Single contiguous arena for all >32-bit pin states: [values (wordCount) | tristates (wordCount)].
		public ulong[] WideWords;

		// ---- Root I/O mapping ----
		public int[] RootInputPins;      // length = rootDesc.InputPins.Length
		public int[] RootOutputSourcePins; // length = rootDesc.OutputPins.Length
		public int[] RootInputWidths;
		public int[] RootOutputWidths;

		// ---- Nodes (topologically ordered; acyclic nodes first, then SCC/cyclic nodes) ----
		public CompiledOp[] ChipOp;
		public int[] ChipInStart;
		public ushort[] ChipInCount;
		public int[] ChipOutStart;
		public ushort[] ChipOutCount;
		public int[] ChipStateOffset; // Offset into ChipStateArena, or index into Luts for CompiledOp.Lut
		public int[] ChipStateLength;

		// Flat input source pin indices for every chip (contiguous per chip: ChipInStart .. +ChipInCount)
		public int[] InputSourcePin;

		// Single contiguous state arena for RAM, ROM, EEPROM, Pulse, Displays, Key, Constant, Button, Toggle.
		public uint[] ChipStateArena;

		// LUTs referenced by CompiledOp.Lut nodes
		public SimChip.FlatLUT[] Luts;
		public bool[] LutSawTriState;
		public string[] LutChipNames;

		// Optional dynamic reordering indices for non-trivial SCCs (cycles).
		public int[] CyclicChipIndices;

		// Optional map of top-level SubChipID -> compiled chip index (for stateful edits/UI displays).
		public readonly Dictionary<int, int> TopLevelStatefulChipMap = new();
		public readonly Dictionary<int, int> EepromTopLevelIdByChip = new();

		public int ChipCount => ChipOp.Length;
		public int PinCount => PinA.Length;

		// ---- Runtime counters ----
		public int SimulationFrame;
		int cachedRtcFrame = -1;
		uint cachedRtcUnixTime;
		uint pcgRngState;
		public readonly Random Rng = new();

		// ---- Optional diagnostics ----
		public bool HasObservedLutTriState { get; private set; }

		// ---- Event-driven evaluation flag (populated in T12) ----
		public bool UseEventDriven;

		// CSR push adjacency: output pin -> consumer chips (populated during Compile for T12).
		internal int[] PinConsumerStart;
		internal int[] PinConsumerChips;
		internal int[] ChipLevel;
		internal int MaxLevel;
		internal int[] AlwaysActiveChips;

		// Event-driven scratch (allocated lazily when UseEventDriven is enabled).
		ulong[] dirtyBits;
		int[] levelHead;
		int[] levelTail;
		int[] nextInLevel;
		ulong[] levelDirtyBits;
		int[] nextTickDirtyList;
		ulong[] nextTickDirtyBits;
		int nextTickDirtyCount;
		bool initializedEventDriven;
		int lastClockPhase = -1;
		uint lastRtcSecond;
		bool rtcEverEvaluated;
		ushort lastSpsVal;
		ushort lastSpcVal;
		bool lastSpsHi;
		bool lastSpcHi;
		bool spsEverEvaluated;
		int[] activePulseFlags;
		int[] activeBuzzerFlags;
		readonly List<int> activePulses = new();
		readonly List<int> activeBuzzers = new();
		readonly List<int> externalDirtyChips = new();
		readonly object externalDirtyLock = new();
		bool hasExternalDirty;
		ulong[] conflictSeenOne;
		ulong[] conflictSeenZero;

		bool RandomBool()
		{
			pcgRngState = pcgRngState * 747796405u + 2891336453u;
			uint result = ((pcgRngState >> (int)((pcgRngState >> 28) + 4)) ^ pcgRngState) * 277803737u;
			result = (result >> 22) ^ result;
			return result < uint.MaxValue / 2u;
		}

		// ---- Compilation intermediate types ----
		struct RawPin
		{
			public ushort Width;
			public bool IsWrapper;
			public bool IsRootInput;
			public int OwnerRawNode; // -1 for root pins
		}

		sealed class RawNode
		{
			public CompiledOp Op;
			public int[] InputRawPins;
			public int[] OutputRawPins;
			public uint[] InitialState;
			public int LutIndex = -1;
			public int TopLevelSubChipID = -1;
			public bool IsEeprom;
			public bool IsBus;
			public bool KeepAsNode;
		}

		public static CompiledSim Compile(ChipDescription rootDesc, ChipLibrary library, bool useLutCollapse = true, HashSet<string> excludeLutNames = null)
		{
			List<RawPin> rawPins = new();
			List<RawNode> rawNodes = new();
			List<int> inEdgeHead = new(); // per rawPin: single incoming source or -1
			List<List<int>> multiInEdges = new(); // populated only when a pin has >= 2 incoming edges
			List<int> inDegree = new();
			Dictionary<string, int> lutNameToIdx = new(ChipDescription.NameComparer);
			List<SimChip.FlatLUT> luts = new();
			List<string> lutNames = new();
			HashSet<string> compileUncacheable = useLutCollapse ? new HashSet<string>(ChipDescription.NameComparer) : null;

			int AllocRawPin(ushort width, bool isWrapper, bool isRootInput, int ownerNode)
			{
				int id = rawPins.Count;
				rawPins.Add(new RawPin { Width = width, IsWrapper = isWrapper, IsRootInput = isRootInput, OwnerRawNode = ownerNode });
				inEdgeHead.Add(-1);
				multiInEdges.Add(null);
				inDegree.Add(0);
				return id;
			}

			void AddRawEdge(int srcPin, int dstPin)
			{
				int deg = inDegree[dstPin];
				if (deg == 0)
				{
					inEdgeHead[dstPin] = srcPin;
				}
				else if (deg == 1)
				{
					multiInEdges[dstPin] = new List<int>(2) { inEdgeHead[dstPin], srcPin };
				}
				else
				{
					multiInEdges[dstPin].Add(srcPin);
				}
				inDegree[dstPin] = deg + 1;
			}

			int[] GetRawDrivers(int dstPin)
			{
				int deg = inDegree[dstPin];
				if (deg == 0) return Array.Empty<int>();
				if (deg == 1) return new[] { inEdgeHead[dstPin] };
				return multiInEdges[dstPin].ToArray();
			}

			// Allocate root I/O pins
			int[] rootInRaw = new int[rootDesc.InputPins.Length];
			int[] rootOutRaw = new int[rootDesc.OutputPins.Length];
			for (int i = 0; i < rootDesc.InputPins.Length; i++)
				rootInRaw[i] = AllocRawPin((ushort)rootDesc.InputPins[i].BitCount.BitCount, isWrapper: false, isRootInput: true, ownerNode: -1);
			for (int i = 0; i < rootDesc.OutputPins.Length; i++)
				rootOutRaw[i] = AllocRawPin((ushort)rootDesc.OutputPins[i].BitCount.BitCount, isWrapper: true, isRootInput: false, ownerNode: -1);

			void ExpandCustomChip(ChipDescription desc, int[] extInRaw, int[] extOutRaw, bool isRoot, int topLevelID)
			{
				int subCount = desc.SubChips.Length;
				int[][] subInRaw = subCount == 0 ? Array.Empty<int[]>() : new int[subCount][];
				int[][] subOutRaw = subCount == 0 ? Array.Empty<int[]>() : new int[subCount][];
				Dictionary<int, int> subIdToIdx = subCount >= 8 ? new Dictionary<int, int>(subCount) : null;

				for (int i = 0; i < subCount; i++)
				{
					SubChipDescription scDesc = desc.SubChips[i];
					if (subIdToIdx != null) subIdToIdx[scDesc.ID] = i;
					ChipDescription full = library.GetChipDescription(scDesc.Name);
					int curTopId = isRoot ? scDesc.ID : topLevelID;

					if (full.ChipType == ChipType.BusTerminus || full.ChipType == ChipType.SevenSegmentDisplay || full.ChipType == ChipType.DisplayLED)
					{
						// BusTerminus and passive display-only chips do not participate in sim outputs.
						subInRaw[i] = new int[full.InputPins.Length];
						for (int p = 0; p < full.InputPins.Length; p++)
							subInRaw[i][p] = AllocRawPin((ushort)full.InputPins[p].BitCount.BitCount, isWrapper: true, isRootInput: false, ownerNode: -1);
						subOutRaw[i] = Array.Empty<int>();
						continue;
					}

					if (full.ChipType == ChipType.Custom)
					{
						bool canCollapse = useLutCollapse
							&& (full.Displays == null || full.Displays.Length == 0)
							&& (excludeLutNames == null || !excludeLutNames.Contains(full.Name));

						if (canCollapse && TryGetOrBuildLut(full, library, compileUncacheable, out SimChip.FlatLUT cachedLut))
						{
							int lutIdx;
							if (!lutNameToIdx.TryGetValue(full.Name, out lutIdx))
							{
								lutIdx = luts.Count;
								luts.Add(cachedLut);
								lutNames.Add(full.Name);
								lutNameToIdx[full.Name] = lutIdx;
							}
							int nodeIdx = rawNodes.Count;
							RawNode ln = new()
							{
								Op = CompiledOp.Lut,
								LutIndex = lutIdx,
								InputRawPins = new int[full.InputPins.Length],
								OutputRawPins = new int[full.OutputPins.Length],
								TopLevelSubChipID = isRoot ? curTopId : -1,
								KeepAsNode = true
							};
							for (int p = 0; p < full.InputPins.Length; p++)
								ln.InputRawPins[p] = AllocRawPin((ushort)full.InputPins[p].BitCount.BitCount, isWrapper: false, isRootInput: false, ownerNode: nodeIdx);
							for (int p = 0; p < full.OutputPins.Length; p++)
								ln.OutputRawPins[p] = AllocRawPin((ushort)full.OutputPins[p].BitCount.BitCount, isWrapper: false, isRootInput: false, ownerNode: nodeIdx);
							rawNodes.Add(ln);
							subInRaw[i] = ln.InputRawPins;
							subOutRaw[i] = ln.OutputRawPins;
							continue;
						}

						// Wrapper custom chip: allocate pass-through wrapper pins and expand inline.
						int[] wIn = new int[full.InputPins.Length];
						int[] wOut = new int[full.OutputPins.Length];
						for (int p = 0; p < full.InputPins.Length; p++)
							wIn[p] = AllocRawPin((ushort)full.InputPins[p].BitCount.BitCount, isWrapper: true, isRootInput: false, ownerNode: -1);
						for (int p = 0; p < full.OutputPins.Length; p++)
							wOut[p] = AllocRawPin((ushort)full.OutputPins[p].BitCount.BitCount, isWrapper: true, isRootInput: false, ownerNode: -1);
						subInRaw[i] = wIn;
						subOutRaw[i] = wOut;
						ExpandCustomChip(full, wIn, wOut, isRoot: false, curTopId);
						continue;
					}

					// Builtin node
					CompiledOp op = MapBuiltinOp(full.ChipType);
					int bNodeIdx = rawNodes.Count;
					RawNode bn = new()
					{
						Op = op,
						InputRawPins = new int[full.InputPins.Length],
						OutputRawPins = new int[full.OutputPins.Length],
						InitialState = scDesc.InternalData,
						TopLevelSubChipID = isRoot ? curTopId : -1,
						IsEeprom = full.ChipType == ChipType.EEPROM_256x16,
						IsBus = full.ChipType == ChipType.Bus,
						KeepAsNode = true
					};
					for (int p = 0; p < full.InputPins.Length; p++)
						bn.InputRawPins[p] = AllocRawPin((ushort)full.InputPins[p].BitCount.BitCount, isWrapper: false, isRootInput: false, ownerNode: bNodeIdx);
					for (int p = 0; p < full.OutputPins.Length; p++)
						bn.OutputRawPins[p] = AllocRawPin((ushort)full.OutputPins[p].BitCount.BitCount, isWrapper: false, isRootInput: false, ownerNode: bNodeIdx);
					rawNodes.Add(bn);
					subInRaw[i] = bn.InputRawPins;
					subOutRaw[i] = bn.OutputRawPins;
				}

				// Resolve internal wires of desc
				int ResolveRaw(PinAddress addr)
				{
					int sIdx = -1;
					if (subIdToIdx != null)
					{
						if (!subIdToIdx.TryGetValue(addr.PinOwnerID, out sIdx)) sIdx = -1;
					}
					else
					{
						for (int k = 0; k < subCount; k++)
						{
							if (desc.SubChips[k].ID == addr.PinOwnerID)
							{
								sIdx = k;
								break;
							}
						}
					}

					if (sIdx >= 0)
					{
						ChipDescription sFull = library.GetChipDescription(desc.SubChips[sIdx].Name);
						for (int p = 0; p < sFull.InputPins.Length; p++)
							if (sFull.InputPins[p].ID == addr.PinID) return subInRaw[sIdx][p];
						for (int p = 0; p < sFull.OutputPins.Length; p++)
							if (sFull.OutputPins[p].ID == addr.PinID) return subOutRaw[sIdx][p];
						return -1;
					}

					for (int p = 0; p < desc.InputPins.Length; p++)
						if (desc.InputPins[p].ID == addr.PinOwnerID) return extInRaw[p];
					for (int p = 0; p < desc.OutputPins.Length; p++)
						if (desc.OutputPins[p].ID == addr.PinOwnerID) return extOutRaw[p];
					return -1;
				}

				WireDescription[] wires = desc.Wires;
				for (int i = 0; i < wires.Length; i++)
				{
					int src = ResolveRaw(wires[i].SourcePinAddress);
					int dst = ResolveRaw(wires[i].TargetPinAddress);
					if (src >= 0 && dst >= 0)
					{
						AddRawEdge(src, dst);
					}
				}
			}

			ExpandCustomChip(rootDesc, rootInRaw, rootOutRaw, isRoot: true, topLevelID: -1);

			// ---- Stage 2: Collapse single-driver wrapper pins; promote multi-driver pins to Conflict nodes ----
			int[] wrapperResolved = new int[rawPins.Count];
			byte[] resolveState = new byte[rawPins.Count]; // 0=unvisited, 1=visiting, 2=done
			for (int i = 0; i < wrapperResolved.Length; i++) wrapperResolved[i] = -1;

			// Promote multi-driver wrapper pins and multi-driver builtin input pins to Conflict nodes.
			int[] conflictNodeForRawPin = new int[rawPins.Count];
			for (int i = 0; i < conflictNodeForRawPin.Length; i++) conflictNodeForRawPin[i] = -1;

			int initialPinCount = rawPins.Count;
			for (int p = 0; p < initialPinCount; p++)
			{
				if (inDegree[p] > 1 && (rawPins[p].IsWrapper || rawPins[p].OwnerRawNode >= 0))
				{
					// Allocate a synthetic Conflict node whose single output replaces p as the driver.
					int cNodeIdx = rawNodes.Count;
					int cOutPin = AllocRawPin(rawPins[p].Width, isWrapper: false, isRootInput: false, ownerNode: cNodeIdx);
					int[] drivers = GetRawDrivers(p);
					rawNodes.Add(new RawNode
					{
						Op = CompiledOp.Conflict,
						InputRawPins = drivers,
						OutputRawPins = new[] { cOutPin },
						KeepAsNode = true
					});
					conflictNodeForRawPin[p] = cOutPin;
				}
			}

			// Helper: resolve any rawPin representing a signal source through single-driver wrapper chains.
			int ResolveDriver(int p)
			{
				if (p < 0) return -1;
				if (p < conflictNodeForRawPin.Length && conflictNodeForRawPin[p] >= 0)
					return conflictNodeForRawPin[p];
				if (!rawPins[p].IsWrapper)
					return p;
				if (resolveState[p] == 2) return wrapperResolved[p];
				if (resolveState[p] == 1) return -1; // pure pass-through cycle -> floating

				resolveState[p] = 1;
				int res = -1;
				if (inDegree[p] == 1)
				{
					res = ResolveDriver(inEdgeHead[p]);
				}
				wrapperResolved[p] = res;
				resolveState[p] = 2;
				return res;
			}

			// Resolve inputs of every node (including Conflict nodes, whose inputs are driver source pins).
			int nodeCount = rawNodes.Count;
			int[][] nodeResolvedInputs = new int[nodeCount][];
			for (int i = 0; i < nodeCount; i++)
			{
				RawNode rn = rawNodes[i];
				int[] ins = rn.InputRawPins;
				int[] resolved = ins.Length == 0 ? Array.Empty<int>() : new int[ins.Length];
				for (int j = 0; j < ins.Length; j++)
				{
					int rp = ins[j];
					if (rn.Op == CompiledOp.Conflict)
					{
						resolved[j] = ResolveDriver(rp);
					}
					else if (rp < conflictNodeForRawPin.Length && conflictNodeForRawPin[rp] >= 0)
					{
						resolved[j] = conflictNodeForRawPin[rp];
					}
					else if (inDegree[rp] == 1)
					{
						resolved[j] = ResolveDriver(inEdgeHead[rp]);
					}
					else
					{
						resolved[j] = -1;
					}
				}
				nodeResolvedInputs[i] = resolved;
			}

			// ---- Stage 3: Build compact final pins & topological order (Kahn + cycle handling) ----
			// Map each surviving raw source pin (root inputs + node outputs) -> final pin index.
			int[] rawToFinalPin = new int[rawPins.Count];
			for (int i = 0; i < rawToFinalPin.Length; i++) rawToFinalPin[i] = -1;

			List<ushort> finalPinWidths = new();
			int AllocFinalPin(ushort width)
			{
				int id = finalPinWidths.Count;
				finalPinWidths.Add(width);
				return id;
			}

			int[] rootInFinal = new int[rootInRaw.Length];
			for (int i = 0; i < rootInRaw.Length; i++)
			{
				int fp = AllocFinalPin(rawPins[rootInRaw[i]].Width);
				rootInFinal[i] = fp;
				rawToFinalPin[rootInRaw[i]] = fp;
			}

			for (int i = 0; i < nodeCount; i++)
			{
				int[] outs = rawNodes[i].OutputRawPins;
				for (int j = 0; j < outs.Length; j++)
				{
					int fp = AllocFinalPin(rawPins[outs[j]].Width);
					rawToFinalPin[outs[j]] = fp;
				}
			}

			// One disconnected sentinel pin per distinct width actually referenced by an unconnected input.
			Dictionary<ushort, int> disconnectedSentinelByWidth = new();
			int GetDisconnectedSentinel(ushort width)
			{
				if (!disconnectedSentinelByWidth.TryGetValue(width, out int fp))
				{
					fp = AllocFinalPin(width);
					disconnectedSentinelByWidth[width] = fp;
				}
				return fp;
			}

			// Map raw node producer of each raw output pin for dependency graph.
			List<int>[] nodeConsumers = new List<int>[nodeCount];
			int[] topoInDeg = new int[nodeCount];
			int[][] nodeFinalInputs = new int[nodeCount][];
			for (int i = 0; i < nodeCount; i++)
			{
				int[] rIns = nodeResolvedInputs[i];
				int[] fIns = rIns.Length == 0 ? Array.Empty<int>() : new int[rIns.Length];
				for (int j = 0; j < rIns.Length; j++)
				{
					int rp = rIns[j];
					if (rp < 0)
					{
						ushort w = rawNodes[i].Op == CompiledOp.Conflict
							? rawPins[rawNodes[i].OutputRawPins[0]].Width
							: rawPins[rawNodes[i].InputRawPins[j]].Width;
						fIns[j] = GetDisconnectedSentinel(w);
						continue;
					}

					fIns[j] = rawToFinalPin[rp];
					int owner = rawPins[rp].OwnerRawNode;
					if (owner >= 0 && owner != i)
					{
						nodeConsumers[owner] ??= new List<int>(2);
						nodeConsumers[owner].Add(i);
						topoInDeg[i]++;
					}
				}
				nodeFinalInputs[i] = fIns;
			}

			// Kahn's forward topological sort + bus-last cycle breaking.
			int[] order = new int[nodeCount];
			int orderCount = 0;
			bool[] visited = new bool[nodeCount];
			int[] nodeLevelRaw = new int[nodeCount];
			Queue<int> ready = new();
			for (int i = 0; i < nodeCount; i++)
			{
				if (topoInDeg[i] == 0) ready.Enqueue(i);
			}

			int fallbackCursor = 0;
			List<int> cyclicNodes = new();
			while (orderCount < nodeCount)
			{
				int next = -1;
				while (ready.Count > 0)
				{
					int cand = ready.Dequeue();
					if (!visited[cand])
					{
						next = cand;
						break;
					}
				}

				if (next < 0)
				{
					// Cycle: pick first unvisited non-bus node; fall back to bus node if only buses remain.
					int busFallback = -1;
					while (fallbackCursor < nodeCount)
					{
						int idx = fallbackCursor++;
						if (visited[idx]) continue;
						if (!rawNodes[idx].IsBus)
						{
							next = idx;
							break;
						}
						if (busFallback < 0) busFallback = idx;
					}
					if (next < 0) next = busFallback;
					cyclicNodes.Add(orderCount);
				}

				visited[next] = true;
				order[orderCount++] = next;

				List<int> consumers = nodeConsumers[next];
				if (consumers != null)
				{
					int nextLvl = nodeLevelRaw[next] + 1;
					for (int k = 0; k < consumers.Count; k++)
					{
						int c = consumers[k];
						if (visited[c]) continue;
						if (nextLvl > nodeLevelRaw[c]) nodeLevelRaw[c] = nextLvl;
						topoInDeg[c]--;
						if (topoInDeg[c] == 0) ready.Enqueue(c);
					}
				}
			}

			// ---- Stage 4: Pack into contiguous SoA arrays ----
			CompiledSim sim = new();
			int pinCount = finalPinWidths.Count;
			sim.PinA = new uint[pinCount];
			sim.PinB = new uint[pinCount];
			sim.PinWidth = finalPinWidths.ToArray();

			// Allocate single WideWords arena for all >32-bit pins.
			int totalWideWords = 0;
			for (int p = 0; p < pinCount; p++)
			{
				if (sim.PinWidth[p] > 32)
				{
					sim.PinB[p] = (uint)totalWideWords;
					totalWideWords += PinStateValue.WordCount(sim.PinWidth[p]) * 2;
				}
			}
			sim.WideWords = totalWideWords == 0 ? Array.Empty<ulong>() : new ulong[totalWideWords];

			// Initialize all pins to disconnected.
			for (int p = 0; p < pinCount; p++)
			{
				SetPinDisconnected(sim, p);
			}

			// Root I/O arrays
			sim.RootInputPins = rootInFinal;
			sim.RootInputWidths = new int[rootDesc.InputPins.Length];
			for (int i = 0; i < rootDesc.InputPins.Length; i++)
				sim.RootInputWidths[i] = rootDesc.InputPins[i].BitCount.BitCount;

			sim.RootOutputSourcePins = new int[rootOutRaw.Length];
			sim.RootOutputWidths = new int[rootDesc.OutputPins.Length];
			for (int i = 0; i < rootOutRaw.Length; i++)
			{
				ushort w = (ushort)rootDesc.OutputPins[i].BitCount.BitCount;
				sim.RootOutputWidths[i] = w;
				int rp = ResolveDriver(rootOutRaw[i]);
				sim.RootOutputSourcePins[i] = rp >= 0 ? rawToFinalPin[rp] : GetDisconnectedSentinel(w);
			}

			// Wait: if root output referenced a new sentinel width after allocating PinA, ensure array reflects it.
			if (finalPinWidths.Count > sim.PinA.Length)
			{
				int oldLen = sim.PinA.Length;
				int newLen = finalPinWidths.Count;
				Array.Resize(ref sim.PinA, newLen);
				Array.Resize(ref sim.PinB, newLen);
				sim.PinWidth = finalPinWidths.ToArray();
				int extraWords = 0;
				for (int p = oldLen; p < newLen; p++)
					if (sim.PinWidth[p] > 32) extraWords += PinStateValue.WordCount(sim.PinWidth[p]) * 2;
				if (extraWords > 0)
				{
					int oldW = sim.WideWords.Length;
					Array.Resize(ref sim.WideWords, oldW + extraWords);
					int curW = oldW;
					for (int p = oldLen; p < newLen; p++)
					{
						if (sim.PinWidth[p] > 32)
						{
							sim.PinB[p] = (uint)curW;
							curW += PinStateValue.WordCount(sim.PinWidth[p]) * 2;
						}
					}
				}
				for (int p = oldLen; p < newLen; p++) SetPinDisconnected(sim, p);
			}

			// Allocate node arrays in topological execution order.
			sim.ChipOp = new CompiledOp[nodeCount];
			sim.ChipInStart = new int[nodeCount];
			sim.ChipInCount = new ushort[nodeCount];
			sim.ChipOutStart = new int[nodeCount];
			sim.ChipOutCount = new ushort[nodeCount];
			sim.ChipStateOffset = new int[nodeCount];
			sim.ChipStateLength = new int[nodeCount];
			sim.ChipLevel = new int[nodeCount];
			sim.Luts = luts.Count == 0 ? Array.Empty<SimChip.FlatLUT>() : luts.ToArray();
			sim.LutSawTriState = luts.Count == 0 ? Array.Empty<bool>() : new bool[luts.Count];
			sim.LutChipNames = luts.Count == 0 ? Array.Empty<string>() : lutNames.ToArray();
			sim.CyclicChipIndices = cyclicNodes.Count == 0 ? Array.Empty<int>() : cyclicNodes.ToArray();

			// Remap raw node outputs so each chip's outputs stay contiguous? We can store an indirection
			// or even simpler: remap Pin IDs in topological order, OR keep OutputPinIndex = rawToFinalPin[rn.OutputRawPins[0]]
			// since every node's outputs were ALREADY allocated contiguously!
			int totalInRefs = 0;
			int totalStateWords = 0;
			int maxLevel = 0;
			List<int> alwaysActive = new();

			for (int ci = 0; ci < nodeCount; ci++)
			{
				RawNode rn = rawNodes[order[ci]];
				totalInRefs += nodeFinalInputs[order[ci]].Length;
				totalStateWords += GetStateSize(rn.Op, rn.InitialState);
				if (nodeLevelRaw[order[ci]] > maxLevel) maxLevel = nodeLevelRaw[order[ci]];
			}

			sim.InputSourcePin = totalInRefs == 0 ? Array.Empty<int>() : new int[totalInRefs];
			sim.ChipStateArena = totalStateWords == 0 ? Array.Empty<uint>() : new uint[totalStateWords];
			sim.MaxLevel = maxLevel;

			int inWrite = 0;
			int stateWrite = 0;
			int[] rawNodeToFinalChip = new int[nodeCount];
			Span<byte> randomBytes = stackalloc byte[4];
			for (int ci = 0; ci < nodeCount; ci++)
			{
				int rawIdx = order[ci];
				rawNodeToFinalChip[rawIdx] = ci;
				RawNode rn = rawNodes[rawIdx];
				int[] fIns = nodeFinalInputs[rawIdx];

				sim.ChipOp[ci] = rn.Op;
				sim.ChipInStart[ci] = inWrite;
				sim.ChipInCount[ci] = (ushort)fIns.Length;
				for (int j = 0; j < fIns.Length; j++) sim.InputSourcePin[inWrite++] = fIns[j];

				sim.ChipOutStart[ci] = rn.OutputRawPins.Length > 0 ? rawToFinalPin[rn.OutputRawPins[0]] : -1;
				sim.ChipOutCount[ci] = (ushort)rn.OutputRawPins.Length;
				sim.ChipLevel[ci] = nodeLevelRaw[rawIdx];

				if (rn.TopLevelSubChipID >= 0)
					sim.TopLevelStatefulChipMap[rn.TopLevelSubChipID] = ci;
				if (rn.IsEeprom && rn.TopLevelSubChipID >= 0)
					sim.EepromTopLevelIdByChip[ci] = rn.TopLevelSubChipID;

				if (rn.Op == CompiledOp.Lut)
				{
					sim.ChipStateOffset[ci] = rn.LutIndex;
					sim.ChipStateLength[ci] = 0;
				}
				else
				{
					int len = GetStateSize(rn.Op, rn.InitialState);
					sim.ChipStateOffset[ci] = stateWrite;
					sim.ChipStateLength[ci] = len;

					if (rn.Op == CompiledOp.Ram8Bit)
					{
						for (int k = 0; k < 256; k++)
						{
							Simulator.rng.NextBytes(randomBytes);
							sim.ChipStateArena[stateWrite + k] = BitConverter.ToUInt32(randomBytes) & 0x00FF00FF;
						}
					}
					else if (rn.InitialState is { Length: > 0 } && len > 0)
					{
						int copyLen = Math.Min(rn.InitialState.Length, len);
						Array.Copy(rn.InitialState, 0, sim.ChipStateArena, stateWrite, copyLen);
					}

					// Initialize clickable display outputs identically to SimChip constructor.
					if (rn.Op == CompiledOp.Toggle && sim.ChipOutCount[ci] > 0)
					{
						bool on = len > 0 && (sim.ChipStateArena[stateWrite] & 1u) == 1u;
						sim.PinA[sim.ChipOutStart[ci]] = on ? Constants.LOGIC_HIGH : Constants.LOGIC_LOW;
					}
					else if (rn.Op == CompiledOp.Button && sim.ChipOutCount[ci] > 0)
					{
						sim.PinA[sim.ChipOutStart[ci]] = Constants.LOGIC_LOW;
					}
					else if ((rn.Op == CompiledOp.DisplayRGBTouch || rn.Op == CompiledOp.DisplayRGBTouch8BitColor) && sim.ChipOutCount[ci] >= 5)
					{
						sim.PinA[sim.ChipOutStart[ci] + 3] = 0;
						sim.PinA[sim.ChipOutStart[ci] + 4] = Constants.LOGIC_LOW;
					}

					stateWrite += len;
				}

				if (rn.Op is CompiledOp.Clock or CompiledOp.Key or CompiledOp.RTC or CompiledOp.SPS)
				{
					alwaysActive.Add(ci);
				}
			}
			sim.AlwaysActiveChips = alwaysActive.Count == 0 ? Array.Empty<int>() : alwaysActive.ToArray();

			// Build CSR push adjacency (output pin -> consumer compiled chips) for T12 event-driven mode.
			int[] consumerCounts = new int[sim.PinCount];
			for (int ci = 0; ci < nodeCount; ci++)
			{
				int s = sim.ChipInStart[ci];
				int c = sim.ChipInCount[ci];
				for (int j = 0; j < c; j++)
				{
					consumerCounts[sim.InputSourcePin[s + j]]++;
				}
			}
			sim.PinConsumerStart = new int[sim.PinCount + 1];
			int totalEdges = 0;
			for (int p = 0; p < sim.PinCount; p++)
			{
				sim.PinConsumerStart[p] = totalEdges;
				totalEdges += consumerCounts[p];
			}
			sim.PinConsumerStart[sim.PinCount] = totalEdges;
			sim.PinConsumerChips = totalEdges == 0 ? Array.Empty<int>() : new int[totalEdges];
			int[] cursor = new int[sim.PinCount];
			Array.Copy(sim.PinConsumerStart, cursor, sim.PinCount);
			for (int ci = 0; ci < nodeCount; ci++)
			{
				int s = sim.ChipInStart[ci];
				int c = sim.ChipInCount[ci];
				for (int j = 0; j < c; j++)
				{
					int p = sim.InputSourcePin[s + j];
					sim.PinConsumerChips[cursor[p]++] = ci;
				}
			}

			return sim;
		}

		static bool TryGetOrBuildLut(ChipDescription desc, ChipLibrary library, HashSet<string> uncacheableNames, out SimChip.FlatLUT cachedLut)
		{
			SimChip.TryGetCacheStatus(desc.Name, out bool found, out bool isCacheable, out cachedLut);
			if (found) return isCacheable;
			if (uncacheableNames != null && uncacheableNames.Contains(desc.Name)) return false;

			// Fast O(1) pre-guards so large non-cacheable custom chips (like RAM-sync) are never probed via SimChip.
			int inputBits = 0;
			int maxPinWidth = 0;
			for (int i = 0; i < desc.InputPins.Length; i++)
			{
				int w = desc.InputPins[i].BitCount.BitCount;
				inputBits += w;
				if (w > maxPinWidth) maxPinWidth = w;
			}
			for (int i = 0; i < desc.OutputPins.Length; i++)
			{
				int w = desc.OutputPins[i].BitCount.BitCount;
				if (w > maxPinWidth) maxPinWidth = w;
			}
			if (inputBits > SimChip.MAX_NUM_INPUT_BITS_WHEN_USER_CACHING
				|| (inputBits > SimChip.MAX_NUM_INPUT_BITS_WHEN_AUTO_CACHING && !desc.ShouldBeCached)
				|| maxPinWidth > SimChip.MAX_PIN_WIDTH_WHEN_CACHING
				|| !SimChip.TryEstimateLutByteSize(inputBits, desc.OutputPins.Length, out _))
			{
				uncacheableNames?.Add(desc.Name);
				return false;
			}

			bool savedUseCaching = Simulator.useCaching;
			int savedFrame = Simulator.simulationFrame;
			try
			{
				Simulator.useCaching = true;
				SimChip probe = Simulator.BuildSimChip(desc, library);
				if (probe.CanCache())
				{
					Simulator.OrderSingleChip(probe);
					probe.EnsureLutLoaded();
				}
				else
				{
					probe.EnsureLutLoaded(); // records negative cache entry safely
				}
				SimChip.TryGetCacheStatus(desc.Name, out found, out isCacheable, out cachedLut);
				if (!found || !isCacheable)
				{
					uncacheableNames?.Add(desc.Name);
					return false;
				}
				return true;
			}
			finally
			{
				Simulator.useCaching = savedUseCaching;
				Simulator.simulationFrame = savedFrame;
			}
		}

		static CompiledOp MapBuiltinOp(ChipType type) => type switch
		{
			ChipType.Nand => CompiledOp.Nand,
			ChipType.TriStateBuffer => CompiledOp.TriStateBuffer,
			ChipType.Clock => CompiledOp.Clock,
			ChipType.Pulse => CompiledOp.Pulse,
			ChipType.Detector => CompiledOp.Detector,
			ChipType.dev_Ram_8Bit => CompiledOp.Ram8Bit,
			ChipType.Rom_256x16 => CompiledOp.Rom256x16,
			ChipType.EEPROM_256x16 => CompiledOp.Eeprom256x16,
			ChipType.DisplayRGB => CompiledOp.DisplayRGB,
			ChipType.DisplayRGB8BitColor => CompiledOp.DisplayRGB8BitColor,
			ChipType.DisplayRGBTouch => CompiledOp.DisplayRGBTouch,
			ChipType.DisplayRGBTouch8BitColor => CompiledOp.DisplayRGBTouch8BitColor,
			ChipType.DisplayDot => CompiledOp.DisplayDot,
			ChipType.Merge_Pin => CompiledOp.Merge,
			ChipType.Split_Pin => CompiledOp.Split,
			ChipType.Key => CompiledOp.Key,
			ChipType.Button => CompiledOp.Button,
			ChipType.Toggle => CompiledOp.Toggle,
			ChipType.Constant_8Bit => CompiledOp.Constant8Bit,
			ChipType.Buzzer => CompiledOp.Buzzer,
			ChipType.RTC => CompiledOp.RTC,
			ChipType.SPS => CompiledOp.SPS,
			_ => CompiledOp.Copy
		};

		static int GetStateSize(CompiledOp op, uint[] initial) => op switch
		{
			CompiledOp.DisplayRGB => 513,
			CompiledOp.DisplayRGB8BitColor => 513,
			CompiledOp.DisplayRGBTouch => 513,
			CompiledOp.DisplayRGBTouch8BitColor => 513,
			CompiledOp.DisplayDot => 513,
			CompiledOp.Ram8Bit => 257,
			_ => initial?.Length ?? 0
		};

		static void SetPinDisconnected(CompiledSim sim, int pin)
		{
			int w = sim.PinWidth[pin];
			if (w <= 16)
			{
				sim.PinA[pin] = 0xFFFF0000u;
			}
			else if (w <= 32)
			{
				sim.PinA[pin] = 0u;
				sim.PinB[pin] = 0xFFFFFFFFu;
			}
			else
			{
				int baseOff = (int)sim.PinB[pin];
				int words = PinStateValue.WordCount(w);
				Array.Clear(sim.WideWords, baseOff, words);
				for (int i = 0; i < words - 1; i++) sim.WideWords[baseOff + words + i] = ulong.MaxValue;
				int rem = w & 63;
				sim.WideWords[baseOff + words + words - 1] = rem == 0 ? ulong.MaxValue : (1UL << rem) - 1UL;
			}
		}

		public void ZeroAllRamChips()
		{
			for (int ci = 0; ci < ChipOp.Length; ci++)
			{
				if (ChipOp[ci] == CompiledOp.Ram8Bit)
				{
					Array.Clear(ChipStateArena, ChipStateOffset[ci], ChipStateLength[ci]);
				}
			}
		}

		public HashSet<string> GetTriStateLutNames()
		{
			HashSet<string> result = new(ChipDescription.NameComparer);
			if (LutSawTriState == null || LutChipNames == null) return result;
			for (int i = 0; i < LutSawTriState.Length && i < LutChipNames.Length; i++)
			{
				if (LutSawTriState[i]) result.Add(LutChipNames[i]);
			}
			return result;
		}

		public void SetRootInput(int index, uint val, uint tri = 0)
		{
			int p = RootInputPins[index];
			int w = PinWidth[p];
			bool changed;
			if (w <= 16)
			{
				uint next = (val & 0xFFFFu) | ((tri & 0xFFFFu) << 16);
				changed = next != PinA[p];
				PinA[p] = next;
			}
			else
			{
				changed = val != PinA[p] || tri != PinB[p];
				PinA[p] = val;
				PinB[p] = tri;
			}
			if (changed && UseEventDriven) MarkPinConsumersDirtyExternal(p);
		}

		public void SetRootInputWide(int index, ulong[] values, ulong[] tristates)
		{
			int p = RootInputPins[index];
			int w = PinWidth[p];
			int words = PinStateValue.WordCount(w);
			int baseOff = (int)PinB[p];
			int rem = w & 63;
			ulong lastMask = rem == 0 ? ulong.MaxValue : (1UL << rem) - 1UL;
			bool changed = false;
			for (int k = 0; k < words; k++)
			{
				ulong mask = k == words - 1 ? lastMask : ulong.MaxValue;
				ulong nv = values != null && k < values.Length ? values[k] & mask : 0UL;
				ulong nt = tristates != null && k < tristates.Length ? tristates[k] & mask : 0UL;
				if (WideWords[baseOff + k] != nv || WideWords[baseOff + words + k] != nt) changed = true;
				WideWords[baseOff + k] = nv;
				WideWords[baseOff + words + k] = nt;
			}
			if (changed && UseEventDriven) MarkPinConsumersDirtyExternal(p);
		}

		public void SetButtonState(int chipIndex, bool pressed)
		{
			if ((uint)chipIndex >= (uint)ChipOp.Length || ChipOp[chipIndex] != CompiledOp.Button) return;
			int p = ChipOutStart[chipIndex];
			uint next = pressed ? Constants.LOGIC_HIGH : Constants.LOGIC_LOW;
			if (PinA[p] != next)
			{
				PinA[p] = next;
				if (UseEventDriven) MarkPinConsumersDirtyExternal(p);
			}
		}

		public void SetToggleState(int chipIndex, bool on)
		{
			if ((uint)chipIndex >= (uint)ChipOp.Length || ChipOp[chipIndex] != CompiledOp.Toggle) return;
			int st = ChipStateOffset[chipIndex];
			if (ChipStateLength[chipIndex] > 0) ChipStateArena[st] = on ? 1u : 0u;
			int p = ChipOutStart[chipIndex];
			uint next = on ? Constants.LOGIC_HIGH : Constants.LOGIC_LOW;
			if (PinA[p] != next)
			{
				PinA[p] = next;
				if (UseEventDriven) MarkPinConsumersDirtyExternal(p);
			}
		}

		public void MarkChipDirtyExternal(int chipIndex)
		{
			lock (externalDirtyLock)
			{
				externalDirtyChips.Add(chipIndex);
				System.Threading.Volatile.Write(ref hasExternalDirty, true);
			}
		}

		void MarkPinConsumersDirtyExternal(int pin)
		{
			if (PinConsumerStart == null) return;
			int s = PinConsumerStart[pin];
			int e = PinConsumerStart[pin + 1];
			if (s == e) return;
			lock (externalDirtyLock)
			{
				for (int i = s; i < e; i++)
				{
					externalDirtyChips.Add(PinConsumerChips[i]);
				}
				System.Threading.Volatile.Write(ref hasExternalDirty, true);
			}
		}

		public void GetRootOutput(int index, out uint val, out uint tri)
		{
			int p = RootOutputSourcePins[index];
			int w = PinWidth[p];
			if (w <= 16)
			{
				uint mask = (1u << w) - 1u;
				uint raw = PinA[p];
				val = raw & mask;
				tri = (raw >> 16) & mask;
			}
			else
			{
				uint mask = w == 32 ? uint.MaxValue : (1u << w) - 1u;
				val = PinA[p] & mask;
				tri = PinB[p] & mask;
			}
		}

		public ushort GetRootOutputTristatedBit(int index, int bitIndex)
		{
			int p = RootOutputSourcePins[index];
			int w = PinWidth[p];
			if (w <= 16)
			{
				uint raw = PinA[p];
				return (ushort)(((raw >> bitIndex) & 1u) | (((raw >> (16 + bitIndex)) & 1u) << 1));
			}
			if (w <= 32)
			{
				return (ushort)(((PinA[p] >> bitIndex) & 1u) | (((PinB[p] >> bitIndex) & 1u) << 1));
			}
			int baseOff = (int)PinB[p];
			int words = PinStateValue.WordCount(w);
			int wd = bitIndex >> 6;
			ulong bit = 1UL << (bitIndex & 63);
			if ((WideWords[baseOff + wd] & bit) != 0) return (ushort)Constants.LOGIC_HIGH;
			if ((WideWords[baseOff + words + wd] & bit) != 0) return (ushort)Constants.LOGIC_DISCONNECTED;
			return (ushort)Constants.LOGIC_LOW;
		}

		public void Step(SimAudio audioState = null)
		{
			pcgRngState = (uint)Rng.Next();
			SimulationFrame++;

			if (UseEventDriven)
			{
				StepEventDriven(audioState);
			}
			else
			{
				StepFull(audioState);
			}
		}

		void StepFull(SimAudio audioState)
		{
			int n = ChipOp.Length;
			int spc = Simulator.stepsPerClockTransition;

			// Nodes stay in fixed topological order (with bus-last cycle breaking) so flat SoA indices remain stable;
			// multi-driver Conflict nodes still sample RandomBool() every step.
			for (int ci = 0; ci < n; ci++)
			{
				EvaluateChip(ci, spc, audioState);
			}
		}

		void EnsureEventDrivenAllocated()
		{
			if (dirtyBits != null) return;
			int n = ChipOp.Length;
			dirtyBits = new ulong[(n + 63) >> 6];
			levelHead = new int[MaxLevel + 1];
			levelTail = new int[MaxLevel + 1];
			for (int i = 0; i <= MaxLevel; i++) { levelHead[i] = -1; levelTail[i] = -1; }
			nextInLevel = new int[n];
			for (int i = 0; i < n; i++) nextInLevel[i] = -1;
			levelDirtyBits = new ulong[((MaxLevel + 1) + 63) >> 6];
			nextTickDirtyList = new int[n];
			nextTickDirtyBits = new ulong[(n + 63) >> 6];
			activePulseFlags = new int[n];
			activeBuzzerFlags = new int[n];
		}

		void EnqueueLevel(int ci)
		{
			int word = ci >> 6;
			ulong bit = 1UL << (ci & 63);
			if ((dirtyBits[word] & bit) != 0) return;
			dirtyBits[word] |= bit;

			int lvl = ChipLevel[ci];
			if (levelHead[lvl] == -1)
			{
				levelHead[lvl] = ci;
				levelTail[lvl] = ci;
				levelDirtyBits[lvl >> 6] |= 1UL << (lvl & 63);
			}
			else
			{
				nextInLevel[levelTail[lvl]] = ci;
				levelTail[lvl] = ci;
			}
			nextInLevel[ci] = -1;
		}

		void EnqueueNextTick(int ci)
		{
			int word = ci >> 6;
			ulong bit = 1UL << (ci & 63);
			if ((nextTickDirtyBits[word] & bit) != 0) return;
			nextTickDirtyBits[word] |= bit;
			nextTickDirtyList[nextTickDirtyCount++] = ci;
		}

		void StepEventDriven(SimAudio audioState)
		{
			EnsureEventDrivenAllocated();
			int n = ChipOp.Length;
			int spc = Simulator.stepsPerClockTransition;

			if (!initializedEventDriven)
			{
				initializedEventDriven = true;
				lastClockPhase = spc != 0 ? ((SimulationFrame / spc) & 1) : -1;
				for (int ci = 0; ci < n; ci++)
				{
					EvaluateChip(ci, spc, audioState);
					if (ChipOp[ci] == CompiledOp.Pulse && (ChipStateArena[ChipStateOffset[ci] + 1] > 0 || (PinA[ChipOutStart[ci]] & 1u) != 0))
					{
						activePulseFlags[ci] = 1;
						activePulses.Add(ci);
					}
					else if (ChipOp[ci] == CompiledOp.Buzzer && (PinA[InputSourcePin[ChipInStart[ci] + 1]] & 0xFFFFu) != 0)
					{
						activeBuzzerFlags[ci] = 1;
						activeBuzzers.Add(ci);
					}
					else if (ChipOp[ci] == CompiledOp.Conflict && HasMultipleActiveDrivers(ci))
					{
						EnqueueNextTick(ci);
					}

					int lvl = ChipLevel[ci];
					int outStart = ChipOutStart[ci];
					int outCount = ChipOutCount[ci];
					for (int o = 0; o < outCount; o++)
					{
						int p = outStart + o;
						int eStart = PinConsumerStart[p];
						int eEnd = PinConsumerStart[p + 1];
						for (int e = eStart; e < eEnd; e++)
						{
							int consumer = PinConsumerChips[e];
							if (ChipLevel[consumer] <= lvl)
								EnqueueNextTick(consumer);
						}
					}
				}
				if (System.Threading.Volatile.Read(ref hasExternalDirty))
				{
					lock (externalDirtyLock)
					{
						externalDirtyChips.Clear();
						System.Threading.Volatile.Write(ref hasExternalDirty, false);
					}
				}
				return;
			}

			// Carry forward backward-edge / self-oscillating chips from previous tick.
			for (int i = 0; i < nextTickDirtyCount; i++)
			{
				int ci = nextTickDirtyList[i];
				nextTickDirtyBits[ci >> 6] &= ~(1UL << (ci & 63));
				EnqueueLevel(ci);
			}
			nextTickDirtyCount = 0;

			// Drain external dirty notifications (root input writes, UI clicks).
			if (System.Threading.Volatile.Read(ref hasExternalDirty))
			{
				lock (externalDirtyLock)
				{
					for (int i = 0; i < externalDirtyChips.Count; i++)
						EnqueueLevel(externalDirtyChips[i]);
					externalDirtyChips.Clear();
					System.Threading.Volatile.Write(ref hasExternalDirty, false);
				}
			}

			// Active pulses & buzzers
			for (int i = activePulses.Count - 1; i >= 0; i--)
			{
				int ci = activePulses[i];
				EnqueueLevel(ci);
			}
			for (int i = activeBuzzers.Count - 1; i >= 0; i--)
			{
				int ci = activeBuzzers[i];
				EnqueueLevel(ci);
			}

			// Schedule clock / RTC / SPS / Key only when their source changes.
			int clkPhase = spc != 0 ? ((SimulationFrame / spc) & 1) : -1;
			bool clockChanged = clkPhase != lastClockPhase;
			lastClockPhase = clkPhase;

			for (int i = 0; i < AlwaysActiveChips.Length; i++)
			{
				int ci = AlwaysActiveChips[i];
				CompiledOp op = ChipOp[ci];
				if (op == CompiledOp.Clock)
				{
					if (clockChanged) EnqueueLevel(ci);
				}
				else if (op == CompiledOp.RTC)
				{
					if (cachedRtcFrame != SimulationFrame)
					{
						cachedRtcFrame = SimulationFrame;
						cachedRtcUnixTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
					}
					if (!rtcEverEvaluated || cachedRtcUnixTime != lastRtcSecond)
					{
						rtcEverEvaluated = true;
						lastRtcSecond = cachedRtcUnixTime;
						EnqueueLevel(ci);
					}
				}
				else if (op == CompiledOp.SPS)
				{
					double tps = Project.ActiveProject != null ? Project.ActiveProject.simAvgTicksPerSec : 0;
					ushort sps = (ushort)tps;
					ushort spc16 = (ushort)spc;
					bool spsHi = tps >= 65536;
					bool spcHi = spc > 65535;
					if (!spsEverEvaluated || sps != lastSpsVal || spc16 != lastSpcVal || spsHi != lastSpsHi || spcHi != lastSpcHi)
					{
						spsEverEvaluated = true;
						lastSpsVal = sps; lastSpcVal = spc16; lastSpsHi = spsHi; lastSpcHi = spcHi;
						EnqueueLevel(ci);
					}
				}
				else
				{
					// Key / Button / Toggle / DisplayRGBTouch
					EnqueueLevel(ci);
				}
			}

			// Drain level buckets in ascending DAG level order using bitset jumps.
			for (int lw = 0; lw < levelDirtyBits.Length; lw++)
			{
				while (levelDirtyBits[lw] != 0)
				{
					int bitIdx = TrailingZeroCount64(levelDirtyBits[lw]);
					levelDirtyBits[lw] &= ~(1UL << bitIdx);
					int lvl = (lw << 6) + bitIdx;

					int ci = levelHead[lvl];
					levelHead[lvl] = -1;
					levelTail[lvl] = -1;

					while (ci != -1)
					{
						int nextCi = nextInLevel[ci];
						nextInLevel[ci] = -1;
						dirtyBits[ci >> 6] &= ~(1UL << (ci & 63));

						bool changed = EvaluateChipWithChangeCheck(ci, spc, audioState);
						CompiledOp op = ChipOp[ci];

						if (op == CompiledOp.Pulse)
						{
							bool active = ChipStateArena[ChipStateOffset[ci] + 1] > 0 || (PinA[ChipOutStart[ci]] & 1u) != 0;
							if (active && activePulseFlags[ci] == 0)
							{
								activePulseFlags[ci] = 1;
								activePulses.Add(ci);
							}
							else if (!active && activePulseFlags[ci] == 1)
							{
								activePulseFlags[ci] = 0;
								activePulses.Remove(ci);
							}
						}
						else if (op == CompiledOp.Buzzer)
						{
							bool active = (PinA[InputSourcePin[ChipInStart[ci] + 1]] & 0xFFFFu) != 0;
							if (active && activeBuzzerFlags[ci] == 0)
							{
								activeBuzzerFlags[ci] = 1;
								activeBuzzers.Add(ci);
							}
							else if (!active && activeBuzzerFlags[ci] == 1)
							{
								activeBuzzerFlags[ci] = 0;
								activeBuzzers.Remove(ci);
							}
						}
						else if (op == CompiledOp.Conflict && HasMultipleActiveDrivers(ci))
						{
							// Live conflicting drivers re-randomize each tick.
							EnqueueNextTick(ci);
						}

						if (changed)
						{
							int outStart = ChipOutStart[ci];
							int outCount = ChipOutCount[ci];
							for (int o = 0; o < outCount; o++)
							{
								int p = outStart + o;
								int eStart = PinConsumerStart[p];
								int eEnd = PinConsumerStart[p + 1];
								for (int e = eStart; e < eEnd; e++)
								{
									int consumer = PinConsumerChips[e];
									int cLvl = ChipLevel[consumer];
									if (cLvl > lvl)
										EnqueueLevel(consumer);
									else
										EnqueueNextTick(consumer);
								}
							}
						}

						ci = nextCi;
					}
				}
			}
		}

		bool HasMultipleActiveDrivers(int ci)
		{
			int s = ChipInStart[ci];
			int c = ChipInCount[ci];
			if (c < 2) return false;
			int outPin = ChipOutStart[ci];
			int w = PinWidth[outPin];
			if (w <= 16)
			{
				uint mask = (1u << w) - 1u;
				uint seenOne = 0u;
				uint seenZero = 0u;
				for (int i = 0; i < c; i++)
				{
					uint vi = PinA[InputSourcePin[s + i]];
					uint driven = ~(vi >> 16) & mask;
					seenOne |= vi & driven;
					seenZero |= ~vi & driven;
					if ((seenOne & seenZero) != 0) return true;
				}
			}
			else if (w <= 32)
			{
				uint mask = w == 32 ? uint.MaxValue : (1u << w) - 1u;
				uint seenOne = 0u;
				uint seenZero = 0u;
				for (int i = 0; i < c; i++)
				{
					int sp = InputSourcePin[s + i];
					uint vi = PinA[sp];
					uint ti = PinB[sp];
					uint driven = ~ti & mask;
					seenOne |= vi & driven;
					seenZero |= ~vi & driven;
					if ((seenOne & seenZero) != 0) return true;
				}
			}
			else
			{
				int words = PinStateValue.WordCount(w);
				int rem = w & 63;
				ulong lastMask = rem == 0 ? ulong.MaxValue : (1UL << rem) - 1UL;
				Span<ulong> seenOne = words <= 16 ? stackalloc ulong[words] : (conflictSeenOne != null && conflictSeenOne.Length >= words ? conflictSeenOne : (conflictSeenOne = new ulong[words])).AsSpan(0, words);
				Span<ulong> seenZero = words <= 16 ? stackalloc ulong[words] : (conflictSeenZero != null && conflictSeenZero.Length >= words ? conflictSeenZero : (conflictSeenZero = new ulong[words])).AsSpan(0, words);
				seenOne.Clear();
				seenZero.Clear();
				for (int i = 0; i < c; i++)
				{
					int bi = (int)PinB[InputSourcePin[s + i]];
					for (int wd = 0; wd < words; wd++)
					{
						ulong mask = wd == words - 1 ? lastMask : ulong.MaxValue;
						ulong vi = WideWords[bi + wd];
						ulong ti = WideWords[bi + words + wd];
						ulong driven = ~ti & mask;
						seenOne[wd] |= vi & driven;
						seenZero[wd] |= ~vi & driven;
						if ((seenOne[wd] & seenZero[wd]) != 0) return true;
					}
				}
			}
			return false;
		}

		static int TrailingZeroCount64(ulong v)
		{
			int c = 0;
			if ((v & 0xFFFFFFFFUL) == 0) { c += 32; v >>= 32; }
			if ((v & 0xFFFFUL) == 0) { c += 16; v >>= 16; }
			if ((v & 0xFFUL) == 0) { c += 8; v >>= 8; }
			if ((v & 0xFUL) == 0) { c += 4; v >>= 4; }
			if ((v & 0x3UL) == 0) { c += 2; v >>= 2; }
			if ((v & 0x1UL) == 0) { c += 1; }
			return c;
		}

		bool EvaluateChipWithChangeCheck(int ci, int spc, SimAudio audioState)
		{
			int outStart = ChipOutStart[ci];
			int outCount = ChipOutCount[ci];
			if (outCount == 0)
			{
				EvaluateChip(ci, spc, audioState);
				return false;
			}

			if (outCount == 1)
			{
				int p = outStart;
				ushort w = PinWidth[p];
				if (w <= 16)
				{
					uint oldA = PinA[p];
					EvaluateChip(ci, spc, audioState);
					return PinA[p] != oldA;
				}
				if (w <= 32)
				{
					uint oldA = PinA[p], oldB = PinB[p];
					EvaluateChip(ci, spc, audioState);
					return PinA[p] != oldA || PinB[p] != oldB;
				}
			}

			// Snapshot outputs for multi-output or wide pins.
			int totalSnapshotWords = 0;
			for (int o = 0; o < outCount; o++)
			{
				int w = PinWidth[outStart + o];
				totalSnapshotWords += w > 32 ? PinStateValue.WordCount(w) * 2 : 2;
			}
			Span<ulong> snap = totalSnapshotWords <= 128 ? stackalloc ulong[totalSnapshotWords] : new ulong[totalSnapshotWords];
			int si = 0;
			for (int o = 0; o < outCount; o++)
			{
				int p = outStart + o;
				int w = PinWidth[p];
				if (w <= 32)
				{
					snap[si++] = PinA[p];
					snap[si++] = PinB[p];
				}
				else
				{
					int b = (int)PinB[p];
					int words = PinStateValue.WordCount(w) * 2;
					for (int k = 0; k < words; k++) snap[si++] = WideWords[b + k];
				}
			}

			EvaluateChip(ci, spc, audioState);

			si = 0;
			for (int o = 0; o < outCount; o++)
			{
				int p = outStart + o;
				int w = PinWidth[p];
				if (w <= 32)
				{
					if (snap[si++] != PinA[p] || snap[si++] != PinB[p]) return true;
				}
				else
				{
					int b = (int)PinB[p];
					int words = PinStateValue.WordCount(w) * 2;
					for (int k = 0; k < words; k++)
						if (snap[si++] != WideWords[b + k]) return true;
				}
			}
			return false;
		}

		void EvaluateChip(int ci, int spc, SimAudio audioState)
		{
			CompiledOp op = ChipOp[ci];
			int inS = ChipInStart[ci];
			int outS = ChipOutStart[ci];

			switch (op)
			{
				case CompiledOp.Nand:
				{
					uint a0 = PinA[InputSourcePin[inS]];
					uint a1 = PinA[InputSourcePin[inS + 1]];
					PinA[outS] = (1u ^ (a0 & a1)) & 1u;
					break;
				}
				case CompiledOp.Copy:
				{
					CopyPinState(InputSourcePin[inS], outS);
					break;
				}
				case CompiledOp.Conflict:
				{
					int cnt = ChipInCount[ci];
					CopyPinState(InputSourcePin[inS], outS);
					int w = PinWidth[outS];
					if (w <= 16)
					{
						uint a = PinA[outS];
						for (int k = 1; k < cnt; k++)
						{
							uint other = PinA[InputSourcePin[inS + k]];
							uint orVal = a | other;
							uint andVal = a & other;
							ushort bitsNew = (ushort)(RandomBool() ? orVal : andVal);
							ushort mask = (ushort)(orVal >> 16);
							bitsNew = (ushort)((bitsNew & ~mask) | ((ushort)orVal & mask));
							ushort triNew = (ushort)(andVal >> 16);
							a = (uint)(bitsNew | (triNew << 16));
						}
						PinA[outS] = a;
					}
					else if (w <= 32)
					{
						uint a = PinA[outS];
						uint b = PinB[outS];
						for (int k = 1; k < cnt; k++)
						{
							int opIdx = InputSourcePin[inS + k];
							uint oa = PinA[opIdx];
							uint ob = PinB[opIdx];
							uint orA = a | oa;
							uint orB = b | ob;
							uint andA = a & oa;
							uint andB = b & ob;
							uint bitsNew = RandomBool() ? orA : andA;
							bitsNew = (bitsNew & ~orB) | (orA & orB);
							a = bitsNew;
							b = andB;
						}
						PinA[outS] = a;
						PinB[outS] = b;
					}
					else
					{
						int words = PinStateValue.WordCount(w);
						int dstBase = (int)PinB[outS];
						for (int k = 1; k < cnt; k++)
						{
							int srcBase = (int)PinB[InputSourcePin[inS + k]];
							bool pickOr = RandomBool();
							for (int wd = 0; wd < words; wd++)
							{
								ulong v0 = WideWords[dstBase + wd];
								ulong t0 = WideWords[dstBase + words + wd];
								ulong v1 = WideWords[srcBase + wd];
								ulong t1 = WideWords[srcBase + words + wd];
								ulong orV = v0 | v1;
								ulong orT = t0 | t1;
								ulong andV = v0 & v1;
								ulong andT = t0 & t1;
								ulong newV = pickOr ? orV : andV;
								newV = (newV & ~orT) | (orV & orT);
								WideWords[dstBase + wd] = newV;
								WideWords[dstBase + words + wd] = andT;
							}
						}
					}
					break;
				}
				case CompiledOp.Lut:
				{
					int lutIdx = ChipStateOffset[ci];
					ref readonly SimChip.FlatLUT lut = ref Luts[lutIdx];
					int inCount = ChipInCount[ci];
					int input = 0;
					for (int i = inCount - 1; i >= 0; i--)
					{
						int srcPin = InputSourcePin[inS + i];
						uint raw = PinA[srcPin];
						if ((raw >> 16) != 0)
						{
							LutSawTriState[lutIdx] = true;
							HasObservedLutTriState = true;
							return;
						}
						int pinSize = PinWidth[srcPin];
						input = (input << pinSize) | (int)(raw & BitArrayHelper.PreComputedSHORTMasks[pinSize]);
					}
					int numOutputs = lut.OutputPinCount;
					int rowOffset = input * numOutputs;
					uint[] data = lut.Data;
					for (int i = 0; i < numOutputs; i++)
					{
						PinA[outS + i] = data[rowOffset + i];
					}
					break;
				}
				case CompiledOp.TriStateBuffer:
				{
					uint enable = PinA[InputSourcePin[inS + 1]];
					if ((enable & 1u) == 1u) CopyPinState(InputSourcePin[inS], outS);
					else PinA[outS] = 0x00010000u;
					break;
				}
				case CompiledOp.Clock:
				{
					bool high = spc != 0 && ((SimulationFrame / spc) & 1) == 0;
					PinA[outS] = high ? Constants.LOGIC_HIGH : Constants.LOGIC_LOW;
					break;
				}
				case CompiledOp.Pulse:
				{
					int st = ChipStateOffset[ci];
					uint inputState = PinA[InputSourcePin[inS]];
					bool pulseInputHigh = (inputState & 1u) == 1u;
					uint remaining = ChipStateArena[st + 1];
					if (remaining == 0 && pulseInputHigh && ChipStateArena[st + 2] == 0)
					{
						remaining = ChipStateArena[st];
						ChipStateArena[st + 1] = remaining;
					}
					uint outputState = 0u;
					if (remaining > 0)
					{
						ChipStateArena[st + 1] = remaining - 1;
						outputState = 1u;
					}
					else if ((inputState >> 1) != 0)
					{
						outputState = 0x00010000u;
					}
					PinA[outS] = outputState;
					ChipStateArena[st + 2] = pulseInputHigh ? 1u : 0u;
					break;
				}
				case CompiledOp.Detector:
				{
					uint raw = PinA[InputSourcePin[inS]];
					uint state = (raw & 1u) != 0 ? Constants.LOGIC_HIGH : ((raw >> 16) & 1u) != 0 ? Constants.LOGIC_DISCONNECTED : Constants.LOGIC_LOW;
					PinA[outS] = 0x00010000u;
					PinA[outS + 1] = 0x00010000u;
					PinA[outS + 2] = 0x00010000u;
					PinA[outS + (int)state] = 1u;
					break;
				}
				case CompiledOp.Key:
				{
					bool held = SimKeyboardHelper.KeyIsHeld(ChipStateArena[ChipStateOffset[ci]]);
					PinA[outS] = held ? Constants.LOGIC_HIGH : Constants.LOGIC_LOW;
					break;
				}
				case CompiledOp.Constant8Bit:
				{
					PinA[outS] = (ushort)ChipStateArena[ChipStateOffset[ci]];
					break;
				}
				case CompiledOp.Ram8Bit:
				{
					int st = ChipStateOffset[ci];
					uint addr = PinA[InputSourcePin[inS]] & 0xFFFFu;
					bool clkHigh = (PinA[InputSourcePin[inS + 4]] & 1u) == 1u;
					bool rising = clkHigh && ChipStateArena[st + 256] == 0;
					ChipStateArena[st + 256] = clkHigh ? 1u : 0u;
					if (rising)
					{
						if ((PinA[InputSourcePin[inS + 3]] & 1u) == 1u)
							Array.Clear(ChipStateArena, st, 256);
						else if ((PinA[InputSourcePin[inS + 2]] & 1u) == 1u)
							ChipStateArena[st + (int)addr] = PinA[InputSourcePin[inS + 1]] & 0xFFFFu;
					}
					PinA[outS] = (ushort)ChipStateArena[st + (int)addr];
					break;
				}
				case CompiledOp.Rom256x16:
				{
					int st = ChipStateOffset[ci];
					uint addr = PinA[InputSourcePin[inS]] & 0xFFFFu;
					uint data = ChipStateArena[st + (int)addr];
					PinA[outS] = (data >> 8) & 0xFFu;
					PinA[outS + 1] = data & 0xFFu;
					break;
				}
				case CompiledOp.Eeprom256x16:
				{
					int st = ChipStateOffset[ci];
					uint addr = PinA[InputSourcePin[inS]] & 0xFFFFu;
					bool isWriting = (PinA[InputSourcePin[inS + 3]] & 1u) == 1u;
					bool clkHigh = (PinA[InputSourcePin[inS + 4]] & 1u) == 1u;
					bool rising = clkHigh && ChipStateArena[st + 256] == 0;
					ChipStateArena[st + 256] = clkHigh ? 1u : 0u;
					if (isWriting && rising)
					{
						uint writeData = (ushort)(((PinA[InputSourcePin[inS + 1]] & 0xFFu) << 8) | (PinA[InputSourcePin[inS + 2]] & 0xFFu));
						ChipStateArena[st + (int)addr] = writeData;
					}
					uint data = ChipStateArena[st + (int)addr];
					PinA[outS] = (data >> 8) & 0xFFu;
					PinA[outS + 1] = data & 0xFFu;
					break;
				}
				case CompiledOp.DisplayRGB:
				case CompiledOp.DisplayRGBTouch:
				{
					StepDisplayRgb(ci, inS, outS, bitsPerChannel: 4);
					break;
				}
				case CompiledOp.DisplayRGB8BitColor:
				case CompiledOp.DisplayRGBTouch8BitColor:
				{
					StepDisplayRgb(ci, inS, outS, bitsPerChannel: 8);
					break;
				}
				case CompiledOp.DisplayDot:
				{
					int st = ChipStateOffset[ci];
					uint addr = PinA[InputSourcePin[inS]] & 0xFFFFu;
					bool clkHigh = (PinA[InputSourcePin[inS + 5]] & 1u) == 1u;
					bool rising = clkHigh && ChipStateArena[st + 512] == 0;
					ChipStateArena[st + 512] = clkHigh ? 1u : 0u;
					if (rising)
					{
						if ((PinA[InputSourcePin[inS + 2]] & 1u) == 1u)
							Array.Clear(ChipStateArena, st + 256, 256);
						else if ((PinA[InputSourcePin[inS + 3]] & 1u) == 1u)
							ChipStateArena[st + 256 + (int)addr] = (PinA[InputSourcePin[inS + 1]] & 1u);
						if ((PinA[InputSourcePin[inS + 4]] & 1u) == 1u)
							Array.Copy(ChipStateArena, st + 256, ChipStateArena, st, 256);
					}
					PinA[outS] = ChipStateArena[st + (int)addr];
					break;
				}
				case CompiledOp.Buzzer:
				{
					if (audioState != null)
					{
						int freqIndex = (int)(PinA[InputSourcePin[inS]] & 0xFFFFu);
						uint volIndex = PinA[InputSourcePin[inS + 1]] & 0xFFFFu;
						audioState.RegisterNote(freqIndex, volIndex);
					}
					break;
				}
				case CompiledOp.SPS:
				{
					double tps = Project.ActiveProject != null ? Project.ActiveProject.simAvgTicksPerSec : 0;
					PinA[outS + 3] = tps >= 65536 ? 1u : 0u;
					PinA[outS + 2] = spc > 65535 ? 1u : 0u;
					PinA[outS + 1] = (ushort)tps;
					PinA[outS] = (ushort)spc;
					break;
				}
				case CompiledOp.RTC:
				{
					if (cachedRtcFrame != SimulationFrame)
					{
						cachedRtcFrame = SimulationFrame;
						cachedRtcUnixTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
					}
					PinA[outS] = cachedRtcUnixTime;
					PinB[outS] = 0u;
					break;
				}
				case CompiledOp.Split:
				{
					EvalSplit(ci, inS, outS);
					break;
				}
				case CompiledOp.Merge:
				{
					EvalMerge(ci, inS, outS);
					break;
				}
				case CompiledOp.Button:
				case CompiledOp.Toggle:
				{
					// Driven externally by UI / initial state.
					break;
				}
			}
		}

		void StepDisplayRgb(int ci, int inS, int outS, int bitsPerChannel)
		{
			int st = ChipStateOffset[ci];
			uint addr = PinA[InputSourcePin[inS]] & 0xFFFFu;
			bool writePin = (PinA[InputSourcePin[inS + 5]] & 1u) == 1u;
			bool clkHigh = (PinA[InputSourcePin[inS + 7]] & 1u) == 1u;
			bool rising = clkHigh && ChipStateArena[st + 512] == 0;
			ChipStateArena[st + 512] = clkHigh ? 1u : 0u;
			if (rising)
			{
				if ((PinA[InputSourcePin[inS + 4]] & 1u) == 1u)
				{
					Array.Clear(ChipStateArena, st + 256, 256);
				}
				else if (writePin)
				{
					uint r = PinA[InputSourcePin[inS + 1]] & 0xFFFFu;
					uint g = PinA[InputSourcePin[inS + 2]] & 0xFFFFu;
					uint b = PinA[InputSourcePin[inS + 3]] & 0xFFFFu;
					ChipStateArena[st + 256 + (int)addr] = r | (g << bitsPerChannel) | (b << (bitsPerChannel * 2));
				}
				if ((PinA[InputSourcePin[inS + 6]] & 1u) == 1u)
				{
					Array.Copy(ChipStateArena, st + 256, ChipStateArena, st, 256);
				}
			}
			uint colData = ChipStateArena[st + (int)addr];
			uint mask = (1u << bitsPerChannel) - 1u;
			PinA[outS] = colData & mask;
			PinA[outS + 1] = (colData >> bitsPerChannel) & mask;
			PinA[outS + 2] = (colData >> (bitsPerChannel * 2)) & mask;
		}

		void CopyPinState(int src, int dst)
		{
			if (src == dst) return;
			int w = PinWidth[dst];
			if (w <= 16)
			{
				PinA[dst] = PinA[src];
			}
			else if (w <= 32)
			{
				PinA[dst] = PinA[src];
				PinB[dst] = PinB[src];
			}
			else
			{
				Array.Copy(WideWords, (int)PinB[src], WideWords, (int)PinB[dst], PinStateValue.WordCount(w) * 2);
			}
		}

		void EvalSplit(int ci, int inS, int outS)
		{
			int src = InputSourcePin[inS];
			int srcWidth = PinWidth[src];
			int outCount = ChipOutCount[ci];
			int targetSize = PinWidth[outS];
			int lastIdx = outCount - 1;

			if (srcWidth <= 16)
			{
				uint a = PinA[src];
				uint fullMask = BitArrayHelper.PreComputedUINTMasks[targetSize];
				for (int i = 0; i < outCount; i++)
					PinA[outS + lastIdx - i] = (a >> (i * targetSize)) & fullMask;
			}
			else if (srcWidth <= 32)
			{
				uint a = PinA[src];
				uint b = PinB[src];
				uint mask = BitArrayHelper.PreComputedSHORTMasks[targetSize];
				for (int i = 0; i < outCount; i++)
				{
					int off = i * targetSize;
					PinA[outS + lastIdx - i] = ((a >> off) & mask) | (((b >> off) & mask) << 16);
				}
			}
			else
			{
				int srcBase = (int)PinB[src];
				int srcWords = PinStateValue.WordCount(srcWidth);
				if (targetSize <= 16)
				{
					for (int i = 0; i < outCount; i++)
					{
						int bitOff = i * targetSize;
						ulong v = BitArrayHelper.ReadBits(WideWords, srcBase, bitOff, targetSize);
						ulong t = BitArrayHelper.ReadBits(WideWords, srcBase + srcWords, bitOff, targetSize);
						PinA[outS + lastIdx - i] = (uint)(v | (t << 16));
					}
				}
				else if (targetSize <= 32)
				{
					for (int i = 0; i < outCount; i++)
					{
						int bitOff = i * targetSize;
						int dp = outS + lastIdx - i;
						PinA[dp] = (uint)BitArrayHelper.ReadBits(WideWords, srcBase, bitOff, targetSize);
						PinB[dp] = (uint)BitArrayHelper.ReadBits(WideWords, srcBase + srcWords, bitOff, targetSize);
					}
				}
				else
				{
					int dstWords = PinStateValue.WordCount(targetSize);
					for (int i = 0; i < outCount; i++)
					{
						int bitOff = i * targetSize;
						int dstBase = (int)PinB[outS + lastIdx - i];
						Array.Clear(WideWords, dstBase, dstWords * 2);
						BitArrayHelper.CopyBits(WideWords, srcBase, bitOff, WideWords, dstBase, 0, targetSize);
						BitArrayHelper.CopyBits(WideWords, srcBase + srcWords, bitOff, WideWords, dstBase + dstWords, 0, targetSize);
					}
				}
			}
		}

		void EvalMerge(int ci, int inS, int outS)
		{
			int outWidth = PinWidth[outS];
			int inCount = ChipInCount[ci];
			int sourceSize = PinWidth[InputSourcePin[inS]];
			int lastIdx = inCount - 1;

			if (outWidth <= 16)
			{
				uint fullMask = BitArrayHelper.PreComputedUINTMasks[sourceSize];
				uint a = PinA[InputSourcePin[inS + lastIdx]] & fullMask;
				for (int i = 1; i < inCount; i++)
					a |= (PinA[InputSourcePin[inS + lastIdx - i]] & fullMask) << (i * sourceSize);
				PinA[outS] = a;
			}
			else if (outWidth <= 32)
			{
				uint mask = BitArrayHelper.PreComputedSHORTMasks[sourceSize];
				uint first = PinA[InputSourcePin[inS + lastIdx]];
				uint a = first & mask;
				uint tri = (first >> 16) & mask;
				for (int i = 1; i < inCount; i++)
				{
					int shift = i * sourceSize;
					uint s = PinA[InputSourcePin[inS + lastIdx - i]];
					a |= (s & mask) << shift;
					tri |= ((s >> 16) & mask) << shift;
				}
				PinA[outS] = a;
				PinB[outS] = tri;
			}
			else
			{
				int dstBase = (int)PinB[outS];
				int dstWords = PinStateValue.WordCount(outWidth);
				Array.Clear(WideWords, dstBase, dstWords * 2);
				if (sourceSize <= 16)
				{
					uint mask = BitArrayHelper.PreComputedSHORTMasks[sourceSize];
					for (int i = 0; i < inCount; i++)
					{
						int bitOff = i * sourceSize;
						uint s = PinA[InputSourcePin[inS + lastIdx - i]];
						BitArrayHelper.WriteBits(WideWords, dstBase, bitOff, sourceSize, s & mask);
						BitArrayHelper.WriteBits(WideWords, dstBase + dstWords, bitOff, sourceSize, (s >> 16) & mask);
					}
				}
				else if (sourceSize <= 32)
				{
					for (int i = 0; i < inCount; i++)
					{
						int bitOff = i * sourceSize;
						int sp = InputSourcePin[inS + lastIdx - i];
						BitArrayHelper.WriteBits(WideWords, dstBase, bitOff, sourceSize, PinA[sp]);
						BitArrayHelper.WriteBits(WideWords, dstBase + dstWords, bitOff, sourceSize, PinB[sp]);
					}
				}
				else
				{
					int srcWords = PinStateValue.WordCount(sourceSize);
					for (int i = 0; i < inCount; i++)
					{
						int bitOff = i * sourceSize;
						int srcBase = (int)PinB[InputSourcePin[inS + lastIdx - i]];
						BitArrayHelper.CopyBits(WideWords, srcBase, 0, WideWords, dstBase, bitOff, sourceSize);
						BitArrayHelper.CopyBits(WideWords, srcBase + srcWords, 0, WideWords, dstBase + dstWords, bitOff, sourceSize);
					}
				}
			}
		}
	}
}
