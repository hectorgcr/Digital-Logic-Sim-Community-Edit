using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DLS.Description;
using DLS.Game;
using DLS.Simulation;
using NUnit.Framework;
using UnityEngine;

namespace DLS.Tests.Editor
{
	public static class TestCircuitHelper
	{
		public static string MainTestPath =>
			Path.GetFullPath(Path.Combine(Application.dataPath, "..", "TestData", "Projects", "MainTest"));

		public static (ProjectDescription projDesc, ChipLibrary library) LoadMainTestLibrary()
		{
			string projDir = MainTestPath;
			ProjectDescription projDesc = Serializer.DeserializeProjectDescription(
				File.ReadAllText(Path.Combine(projDir, "ProjectDescription.json")));
			projDesc.ProjectName = "MainTest";
			projDesc.pinBitCounts ??= new List<PinBitCount>(Project.PinBitCounts);
			if (projDesc.pinBitCounts.Count == 0) projDesc.pinBitCounts.AddRange(Project.PinBitCounts);
			projDesc.SplitMergePairs ??= new List<KeyValuePair<PinBitCount, PinBitCount>>(Project.SplitMergePairs);
			if (projDesc.SplitMergePairs.Count == 0) projDesc.SplitMergePairs.AddRange(Project.SplitMergePairs);

			// Ensure common pin sizes/pairs referenced by custom chips exist
			EnsurePinBitCount(projDesc.pinBitCounts, 1);
			EnsurePinBitCount(projDesc.pinBitCounts, 4);
			EnsurePinBitCount(projDesc.pinBitCounts, 8);
			EnsurePinBitCount(projDesc.pinBitCounts, 16);
			EnsurePinBitCount(projDesc.pinBitCounts, 32);

			ChipDescription[] builtins = BuiltinChipCreator.CreateAllBuiltinChipDescriptions(projDesc);
			string chipsDir = Path.Combine(projDir, "Chips");
			List<ChipDescription> custom = new();
			HashSet<string> customNames = new(ChipDescription.NameComparer);

			foreach (string name in projDesc.AllCustomChipNames)
			{
				string path = Path.Combine(chipsDir, name + ".json");
				if (!File.Exists(path)) continue;
				ChipDescription desc = Serializer.DeserializeChipDescription(File.ReadAllText(path));
				if (desc == null) continue;
				desc.SubChips ??= Array.Empty<SubChipDescription>();
				desc.InputPins ??= Array.Empty<PinDescription>();
				desc.OutputPins ??= Array.Empty<PinDescription>();
				desc.Wires ??= Array.Empty<WireDescription>();
				custom.Add(desc);
				customNames.Add(desc.Name);
			}

			builtins = builtins.Where(b => !customNames.Contains(b.Name)).ToArray();
			ChipLibrary library = new(custom.ToArray(), builtins);
			return (projDesc, library);
		}

		public static void EnsurePinBitCount(List<PinBitCount> list, int bits)
		{
			if (!list.Any(p => p.BitCount == bits)) list.Add((PinBitCount)bits);
		}

		public static Project InitTestProject()
		{
			var (projDesc, library) = LoadMainTestLibrary();
			return InitTestProject(projDesc, library);
		}

		public static Project InitTestProject(ProjectDescription projDesc, ChipLibrary library)
		{
			Project proj = new(projDesc, library);
			Project.ActiveProject = proj;
			Simulator.Reset();
			Simulator.useCaching = true;
			Simulator.stepsPerClockTransition = 1;
			Simulator.needsOrderPass = true;
			SimChip.ClearCombinationalCaches();
			return proj;
		}

		public static void ZeroAllRamChips(SimChip chip)
		{
			if (chip == null) return;
			if (chip.ChipType == ChipType.dev_Ram_8Bit)
			{
				Array.Clear(chip.InternalState, 0, chip.InternalState.Length);
			}
			for (int i = 0; i < chip.SubChips.Length; i++)
			{
				ZeroAllRamChips(chip.SubChips[i]);
			}
		}

		public static (int totalChips, int builtinChips) CountSimChips(SimChip chip)
		{
			int total = 1;
			int builtins = chip.IsBuiltin ? 1 : 0;
			for (int i = 0; i < chip.SubChips.Length; i++)
			{
				var c = CountSimChips(chip.SubChips[i]);
				total += c.totalChips;
				builtins += c.builtinChips;
			}
			return (total, builtins);
		}

		public static void SetPinValue(SimPin pin, ulong val, ulong tri = 0)
		{
			int size = pin.State.size;
			if (size <= 16)
			{
				pin.State.SetShortTristateAndValue((ushort)tri, (ushort)val);
			}
			else if (size <= 32)
			{
				pin.State.SetMedium((uint)val, (uint)tri);
			}
			else
			{
				SetPinWide(ref pin.State, new[] { val }, new[] { tri });
			}
		}

		public static void SetPinWide(ref PinStateValue state, ulong[] values, ulong[] tristates)
		{
			state.EnsureBigWords();
			Array.Clear(state.BigWords, 0, state.BigWords.Length);
			int words = PinStateValue.WordCount(state.size);
			int lastRem = state.size & 63;
			ulong lastMask = lastRem == 0 ? ulong.MaxValue : (1UL << lastRem) - 1UL;
			for (int w = 0; w < words; w++)
			{
				ulong mask = w == words - 1 ? lastMask : ulong.MaxValue;
				if (values != null && w < values.Length) state.BigWords[w] = values[w] & mask;
				if (tristates != null && w < tristates.Length) state.BigWords[words + w] = tristates[w] & mask;
			}
		}

		public static string FormatPinState(in PinStateValue state)
		{
			int size = state.size;
			if (size <= 16)
			{
				uint raw = state.GetShort();
				uint mask = (1u << size) - 1u;
				return $"{raw & mask:X}:{((raw >> 16) & mask):X}";
			}
			if (size <= 32)
			{
				uint mask = size == 32 ? uint.MaxValue : (1u << size) - 1u;
				return $"{state.GetMediumValues() & mask:X}:{state.GetMediumTristate() & mask:X}";
			}

			StringBuilder sbV = new((size + 3) / 4);
			StringBuilder sbT = new((size + 3) / 4);
			for (int nibble = (size - 1) / 4; nibble >= 0; nibble--)
			{
				int vN = 0;
				int tN = 0;
				for (int j = 0; j < 4; j++)
				{
					int idx = nibble * 4 + j;
					if (idx >= size) continue;
					ushort tv = state.GetTristatedValue(idx);
					if (tv == PinStateValue.LOGIC_HIGH) vN |= 1 << j;
					else if (tv == PinStateValue.LOGIC_DISCONNECTED) tN |= 1 << j;
				}
				sbV.Append(vN.ToString("X"));
				sbT.Append(tN.ToString("X"));
			}
			return $"{sbV}:{sbT}";
		}

		public static string SnapshotOutputs(SimChip chip)
		{
			StringBuilder sb = new();
			for (int i = 0; i < chip.OutputPins.Length; i++)
			{
				if (i > 0) sb.Append('|');
				sb.Append(FormatPinState(in chip.OutputPins[i].State));
			}
			return sb.ToString();
		}

		public static ChipDescription MakeCustomChip(
			string name,
			PinDescription[] inputs,
			PinDescription[] outputs,
			SubChipDescription[] subchips,
			WireDescription[] wires,
			bool shouldBeCached = false)
		{
			return new ChipDescription
			{
				Name = name,
				ChipType = ChipType.Custom,
				ShouldBeCached = shouldBeCached,
				CanBeCached = true,
				InputPins = inputs ?? Array.Empty<PinDescription>(),
				OutputPins = outputs ?? Array.Empty<PinDescription>(),
				SubChips = subchips ?? Array.Empty<SubChipDescription>(),
				Wires = wires ?? Array.Empty<WireDescription>(),
				Displays = Array.Empty<DisplayDescription>()
			};
		}

		public static PinDescription Pin(string name, int id, int bits) => new()
		{
			Name = name,
			ID = id,
			BitCount = (PinBitCount)bits
		};

		public static SubChipDescription Sub(string name, int id, uint[] internalData = null) => new()
		{
			Name = name,
			ID = id,
			InternalData = internalData ?? Array.Empty<uint>(),
			OutputPinColourInfo = Array.Empty<OutputPinColourInfo>()
		};

		public static WireDescription Wire(int srcOwner, int srcPin, int dstOwner, int dstPin) => new()
		{
			SourcePinAddress = new PinAddress(srcOwner, srcPin),
			TargetPinAddress = new PinAddress(dstOwner, dstPin),
			Points = new[] { Vector2.zero, Vector2.right }
		};

		public static ChipDescription CreateCustomSplitChip(string name, int inBits, int outBits)
		{
			int count = inBits / outBits;
			PinDescription[] outs = new PinDescription[count];
			for (int i = 0; i < count; i++)
				outs[i] = Pin($"O{i}", i + 1, outBits);
			return new ChipDescription
			{
				Name = name,
				ChipType = ChipType.Split_Pin,
				CanBeCached = true,
				InputPins = new[] { Pin("IN", 0, inBits) },
				OutputPins = outs,
				SubChips = Array.Empty<SubChipDescription>(),
				Wires = Array.Empty<WireDescription>(),
				Displays = Array.Empty<DisplayDescription>()
			};
		}

		public static ChipDescription CreateCustomMergeChip(string name, int inBits, int outBits)
		{
			int count = outBits / inBits;
			PinDescription[] ins = new PinDescription[count];
			for (int i = 0; i < count; i++)
				ins[i] = Pin($"I{i}", i, inBits);
			return new ChipDescription
			{
				Name = name,
				ChipType = ChipType.Merge_Pin,
				CanBeCached = true,
				InputPins = ins,
				OutputPins = new[] { Pin("OUT", count, outBits) },
				SubChips = Array.Empty<SubChipDescription>(),
				Wires = Array.Empty<WireDescription>(),
				Displays = Array.Empty<DisplayDescription>()
			};
		}

		public static ChipDescription CreateCustomBusChip(string name, int bits)
		{
			return new ChipDescription
			{
				Name = name,
				ChipType = ChipType.Bus,
				CanBeCached = true,
				InputPins = new[] { Pin("IN", 0, bits) },
				OutputPins = new[] { Pin("OUT", 1, bits) },
				SubChips = Array.Empty<SubChipDescription>(),
				Wires = Array.Empty<WireDescription>(),
				Displays = Array.Empty<DisplayDescription>()
			};
		}

		public static ChipLibrary AddChipToLibrary(ChipLibrary lib, ChipDescription desc)
		{
			lib.NotifyChipSaved(desc);
			return lib;
		}

		public static void StepMany(SimChip chip, int count, SimAudio audio = null)
		{
			audio ??= new SimAudio();
			for (int i = 0; i < count; i++)
			{
				Simulator.RunSimulationStep(chip, Array.Empty<DevPinInstance>(), audio);
			}
		}

		public static SimChip BuildAndSettle(ChipDescription desc, ChipLibrary lib, Action<SimChip> init = null)
		{
			SimChip chip = Simulator.BuildSimChip(desc, lib);
			ZeroAllRamChips(chip);
			init?.Invoke(chip);
			Simulator.needsOrderPass = true;
			StepMany(chip, 1);
			return chip;
		}
	}

	[TestFixture]
	public class SimulationGoldenTests
	{
		ProjectDescription projDesc;
		ChipLibrary library;

		[SetUp]
		public void SetUp()
		{
			(projDesc, library) = TestCircuitHelper.LoadMainTestLibrary();
			TestCircuitHelper.InitTestProject(projDesc, library);
		}

		[Test]
		public void MainTest_LoadAndCounts()
		{
			string[] expectedChips = { "ADDER-8", "ALU-8", "DOUBLE DABBLE", "RAM-sync", "RAM-256×8 (async)", "WIP2", "TEST MergeSplit", "MEM-256" };
			foreach (string name in expectedChips)
			{
				Assert.IsTrue(library.HasChip(name), $"Missing chip {name} in MainTest");
			}

			Simulator.useCaching = false;
			var ramSyncUncached = Simulator.BuildSimChip(library.GetChipDescription("RAM-sync"), library);
			var uncachedCounts = TestCircuitHelper.CountSimChips(ramSyncUncached);
			TestContext.WriteLine($"RAM-sync (uncached): total={uncachedCounts.totalChips}, builtins={uncachedCounts.builtinChips}");
			Assert.AreEqual(26215, uncachedCounts.totalChips);

			Simulator.useCaching = true;
			SimChip.ClearCombinationalCaches();
			var ramSyncCached = Simulator.BuildSimChip(library.GetChipDescription("RAM-sync"), library);
			var cachedCounts = TestCircuitHelper.CountSimChips(ramSyncCached);
			TestContext.WriteLine($"RAM-sync (collapsed LUTs): total={cachedCounts.totalChips}, builtins={cachedCounts.builtinChips}");
			Assert.IsTrue(cachedCounts.totalChips < uncachedCounts.totalChips, "Collapsed RAM-sync should have fewer SimChips than uncached");
		}

		[Test]
		public void MainTest_CombinationalGolden()
		{
			// ADDER-8: (a, b, cin) -> (sum)
			CheckMainTestGolden("ADDER-8", new[]
			{
				new ulong[] { 0, 0, 0 },
				new ulong[] { 15, 27, 0 },
				new ulong[] { 200, 100, 1 },
				new ulong[] { 255, 255, 1 },
				new ulong[] { 0x55, 0xAA, 0 },
			}, 4, new[] { "0:0", "2A:0", "2D:0", "FF:0", "FF:0" });

			// ALU-8: (a, b, op2, op1, op0, out) -> (result, zero)
			CheckMainTestGolden("ALU-8", new[]
			{
				new ulong[] { 10, 5, 0, 0, 0, 1 },
				new ulong[] { 10, 10, 0, 0, 1, 1 },
				new ulong[] { 0xF0, 0x3C, 0, 1, 0, 1 },
				new ulong[] { 0xAA, 0x55, 0, 1, 1, 1 },
				new ulong[] { 0x0F, 0x00, 1, 0, 0, 1 },
				new ulong[] { 42, 7, 0, 0, 0, 0 },
			}, 8, new[] { "F:0|0:0", "0:0|1:0", "30:0|0:0", "FF:0|0:0", "1E:1|0:0", "0:FF|0:0" });

			// DOUBLE DABBLE: 8 single-bit inputs (MSB..LSB) -> 12 single-bit BCD outputs
			CheckMainTestGolden("DOUBLE DABBLE", new[]
			{
				new ulong[] { 0, 0, 0, 0, 0, 0, 0, 0 },
				new ulong[] { 0, 0, 1, 0, 1, 0, 1, 0 }, // 42
				new ulong[] { 1, 1, 1, 1, 1, 1, 1, 1 }, // 255
				new ulong[] { 1, 0, 0, 0, 0, 0, 0, 0 }, // 128
				new ulong[] { 0, 1, 1, 0, 0, 0, 1, 1 }, // 99
			}, 8, new[]
			{
				"0:1|0:1|0:0|0:0|0:0|0:0|0:0|0:0|0:0|0:0|0:0|0:0",
				"0:1|0:1|0:0|0:0|0:0|1:0|0:0|0:0|0:0|0:0|1:0|0:0",
				"0:1|0:1|1:0|0:0|0:0|1:0|0:0|1:0|0:0|1:0|0:0|1:0",
				"0:1|0:1|0:0|1:0|0:0|0:0|1:0|0:0|1:0|0:0|0:0|0:0",
				"0:1|0:1|0:0|0:0|1:0|0:0|0:0|1:0|1:0|0:0|0:0|1:0",
			});

			// TEST MergeSplit: 0 inputs, constant internal outputs
			CheckMainTestGolden("TEST MergeSplit", new[]
			{
				Array.Empty<ulong>()
			}, 8, new[] { "41:3A|4:3|41:3A|C:2|0:0|0:1|1:0|1:0|0:1|0:0" });
		}

		[Test]
		public void MainTest_SequentialGolden()
		{
			// RAM-sync: (STORE, CLOCK, ADDR, DATA) -> (OUT)
			SimChip ramSync = Simulator.BuildSimChip(library.GetChipDescription("RAM-sync"), library);
			TestCircuitHelper.ZeroAllRamChips(ramSync);
			SimAudio audio = new();
			List<string> trace = new();

			// Write addr 5 = 0xAB, addr 12 = 0x34, then read both back
			(ulong store, ulong clk, ulong addr, ulong data)[] seq =
			{
				(1, 0, 5, 0xAB),
				(1, 1, 5, 0xAB),
				(1, 0, 12, 0x34),
				(1, 1, 12, 0x34),
				(0, 0, 5, 0),
				(0, 1, 5, 0),
				(0, 0, 12, 0),
				(0, 1, 12, 0),
				(0, 0, 99, 0),
			};

			foreach (var s in seq)
			{
				TestCircuitHelper.SetPinValue(ramSync.InputPins[0], s.store);
				TestCircuitHelper.SetPinValue(ramSync.InputPins[1], s.clk);
				TestCircuitHelper.SetPinValue(ramSync.InputPins[2], s.addr);
				TestCircuitHelper.SetPinValue(ramSync.InputPins[3], s.data);
				TestCircuitHelper.StepMany(ramSync, 8, audio);
				trace.Add(TestCircuitHelper.SnapshotOutputs(ramSync));
			}
			TestContext.WriteLine("RAM-sync trace: " + string.Join(",", trace));
			Assert.AreEqual("0:FF,0:FF,0:FF,0:FF,0:FF,0:FF,0:FF,0:FF,0:FF", string.Join(",", trace), "RAM-sync baseline trace");

			// RAM-256x8 (async): (STORE, ADDR, DATA) -> (OUT)
			SimChip ramAsync = Simulator.BuildSimChip(library.GetChipDescription("RAM-256×8 (async)"), library);
			TestCircuitHelper.ZeroAllRamChips(ramAsync);
			List<string> asyncTrace = new();
			(ulong store, ulong addr, ulong data)[] aseq =
			{
				(1, 7, 0x5E),
				(0, 7, 0),
				(1, 200, 0xC1),
				(0, 7, 0),
				(0, 200, 0),
				(0, 8, 0),
			};
			foreach (var s in aseq)
			{
				TestCircuitHelper.SetPinValue(ramAsync.InputPins[0], s.store);
				TestCircuitHelper.SetPinValue(ramAsync.InputPins[1], s.addr);
				TestCircuitHelper.SetPinValue(ramAsync.InputPins[2], s.data);
				TestCircuitHelper.StepMany(ramAsync, 8, audio);
				asyncTrace.Add(TestCircuitHelper.SnapshotOutputs(ramAsync));
			}
			TestContext.WriteLine("RAM-async trace: " + string.Join(",", asyncTrace));
			Assert.AreEqual("0:FF,0:FF,0:FF,0:FF,0:FF,0:FF", string.Join(",", asyncTrace), "RAM-async baseline trace");

			// WIP2: (IN:1) -> (OUT-8, A, B)
			SimChip wip2 = Simulator.BuildSimChip(library.GetChipDescription("WIP2"), library);
			TestCircuitHelper.ZeroAllRamChips(wip2);
			List<string> wipTrace = new();
			for (int i = 0; i < 6; i++)
			{
				TestCircuitHelper.SetPinValue(wip2.InputPins[0], (ulong)(i & 1));
				TestCircuitHelper.StepMany(wip2, 4, audio);
				wipTrace.Add(TestCircuitHelper.SnapshotOutputs(wip2));
			}
			TestContext.WriteLine("WIP2 trace: " + string.Join(",", wipTrace));
			Assert.AreEqual("0:FF|0:FF|0:FF,0:FF|0:FF|0:FF,0:FF|0:FF|0:FF,0:FF|0:FF|0:FF,0:FF|0:FF|0:FF,0:FF|0:FF|0:FF", string.Join(",", wipTrace), "WIP2 baseline trace");
		}

		void CheckMainTestGolden(string chipName, ulong[][] vectors, int settleSteps, string[] expected)
		{
			SimChip chip = Simulator.BuildSimChip(library.GetChipDescription(chipName), library);
			TestCircuitHelper.ZeroAllRamChips(chip);
			SimAudio audio = new();
			List<string> actual = new();
			foreach (ulong[] vec in vectors)
			{
				for (int i = 0; i < vec.Length; i++)
					TestCircuitHelper.SetPinValue(chip.InputPins[i], vec[i]);
				TestCircuitHelper.StepMany(chip, settleSteps, audio);
				actual.Add(TestCircuitHelper.SnapshotOutputs(chip));
			}
			TestContext.WriteLine($"{chipName} trace: " + string.Join(",", actual));
			if (expected.Length == vectors.Length)
			{
				for (int i = 0; i < expected.Length; i++)
					Assert.AreEqual(expected[i], actual[i], $"{chipName} vector {i}");
			}
		}

		[Test]
		public void MergeSplitBus_AllWidths()
		{
			(int total, int part)[] cases =
			{
				(1, 1), (8, 1), (16, 4), (32, 8),
				(64, 8), (65, 1), (72, 8), (72, 24),
				(96, 32), (128, 64), (144, 72),
				(256, 64), (256, 16), (256, 8), (512, 64)
			};

			foreach (var (total, part) in cases)
			{
				string mergeName = $"TEST_MERGE_{total}_{part}";
				string splitName = $"TEST_SPLIT_{total}_{part}";
				string busName = $"TEST_BUS_{total}";
				library.NotifyChipSaved(TestCircuitHelper.CreateCustomMergeChip(mergeName, part, total));
				library.NotifyChipSaved(TestCircuitHelper.CreateCustomSplitChip(splitName, total, part));
				library.NotifyChipSaved(TestCircuitHelper.CreateCustomBusChip(busName, total));

				int numParts = total / part;
				var ins = new PinDescription[numParts];
				var outs = new PinDescription[numParts];
				var wires = new List<WireDescription>();
				for (int i = 0; i < numParts; i++)
				{
					ins[i] = TestCircuitHelper.Pin($"I{i}", 100 + i, part);
					outs[i] = TestCircuitHelper.Pin($"O{i}", 200 + i, part);
					wires.Add(TestCircuitHelper.Wire(100 + i, 0, 1, i));
					wires.Add(TestCircuitHelper.Wire(3, i + 1, 200 + i, 0));
				}
				wires.Add(TestCircuitHelper.Wire(1, numParts, 2, 0));
				wires.Add(TestCircuitHelper.Wire(2, 1, 3, 0));

				var top = TestCircuitHelper.MakeCustomChip($"TOP_{total}_{part}", ins, outs, new[]
				{
					TestCircuitHelper.Sub(mergeName, 1),
					TestCircuitHelper.Sub(busName, 2),
					TestCircuitHelper.Sub(splitName, 3)
				}, wires.ToArray());

				SimChip sim = Simulator.BuildSimChip(top, library);
				for (int i = 0; i < numParts; i++)
				{
					if (part <= 32)
					{
						ulong mask = part == 32 ? uint.MaxValue : (1UL << part) - 1UL;
						ulong val = (0xA55A_C33C_1234_5678UL ^ (ulong)(i * 37 + 13)) & mask;
						ulong tri = (i % 3 == 0) ? (1UL << (part > 1 ? 1 : 0)) & mask : 0UL;
						val &= ~tri;
						TestCircuitHelper.SetPinValue(sim.InputPins[i], val, tri);
					}
					else
					{
						int words = (part + 63) >> 6;
						ulong[] vals = new ulong[words];
						ulong[] tris = new ulong[words];
						for (int w = 0; w < words; w++)
						{
							ulong remMask = (w == words - 1 && (part & 63) != 0) ? (1UL << (part & 63)) - 1UL : ulong.MaxValue;
							tris[w] = ((w == 0 ? 0x2UL : 0x4UL) << (i & 3)) & remMask;
							vals[w] = (0xF0E1D2C3B4A59687UL ^ (ulong)(i * 131 + w * 17)) & remMask & ~tris[w];
						}
						TestCircuitHelper.SetPinWide(ref sim.InputPins[i].State, vals, tris);
					}
				}

				TestCircuitHelper.StepMany(sim, 3);
				for (int i = 0; i < numParts; i++)
				{
					Assert.AreEqual(
						TestCircuitHelper.FormatPinState(in sim.InputPins[i].State),
						TestCircuitHelper.FormatPinState(in sim.OutputPins[i].State),
						$"Roundtrip mismatch for {total}/{part} pin {i}");
				}
			}
		}

		[Test]
		public void MultiDriverConflicts_AllWidths()
		{
			int[] widths = { 1, 8, 16, 32, 64, 65, 128, 256 };
			foreach (int w in widths)
			{
				var top = TestCircuitHelper.MakeCustomChip($"CONFLICT_{w}",
					new[] { TestCircuitHelper.Pin("A", 1, w), TestCircuitHelper.Pin("B", 2, w) },
					new[] { TestCircuitHelper.Pin("O", 3, w) },
					Array.Empty<SubChipDescription>(),
					new[]
					{
						TestCircuitHelper.Wire(1, 0, 3, 0),
						TestCircuitHelper.Wire(2, 0, 3, 0)
					});

				SimChip sim = Simulator.BuildSimChip(top, library);
				ulong[] allZero = new ulong[(w + 63) >> 6];
				ulong[] allOne = new ulong[(w + 63) >> 6];
				for (int k = 0; k < allOne.Length; k++)
				{
					allOne[k] = (k == allOne.Length - 1 && (w & 63) != 0) ? (1UL << (w & 63)) - 1UL : ulong.MaxValue;
				}

				void SetPair(bool aHigh, bool aTri, bool bHigh, bool bTri)
				{
					if (w <= 32)
					{
						ulong mask = w == 32 ? uint.MaxValue : (1UL << w) - 1UL;
						TestCircuitHelper.SetPinValue(sim.InputPins[0], aHigh ? mask : 0UL, aTri ? mask : 0UL);
						TestCircuitHelper.SetPinValue(sim.InputPins[1], bHigh ? mask : 0UL, bTri ? mask : 0UL);
					}
					else
					{
						TestCircuitHelper.SetPinWide(ref sim.InputPins[0].State, aHigh ? allOne : allZero, aTri ? allOne : allZero);
						TestCircuitHelper.SetPinWide(ref sim.InputPins[1].State, bHigh ? allOne : allZero, bTri ? allOne : allZero);
					}
					TestCircuitHelper.StepMany(sim, 2);
				}

				// Both Z -> Z
				SetPair(false, true, false, true);
				for (int b = 0; b < w; b++)
					Assert.AreEqual(PinStateValue.LOGIC_DISCONNECTED, sim.OutputPins[0].State.GetTristatedValue(b), $"w={w} Z+Z bit {b}");

				// Z + 0 -> 0
				SetPair(false, true, false, false);
				for (int b = 0; b < w; b++)
					Assert.AreEqual(PinStateValue.LOGIC_LOW, sim.OutputPins[0].State.GetTristatedValue(b), $"w={w} Z+0 bit {b}");

				// Z + 1 -> 1
				SetPair(false, true, true, false);
				for (int b = 0; b < w; b++)
					Assert.AreEqual(PinStateValue.LOGIC_HIGH, sim.OutputPins[0].State.GetTristatedValue(b), $"w={w} Z+1 bit {b}");

				// 1 + Z -> 1
				SetPair(true, false, false, true);
				for (int b = 0; b < w; b++)
					Assert.AreEqual(PinStateValue.LOGIC_HIGH, sim.OutputPins[0].State.GetTristatedValue(b), $"w={w} 1+Z bit {b}");

				// 1 + 1 -> 1
				SetPair(true, false, true, false);
				for (int b = 0; b < w; b++)
					Assert.AreEqual(PinStateValue.LOGIC_HIGH, sim.OutputPins[0].State.GetTristatedValue(b), $"w={w} 1+1 bit {b}");

				// 0 + 0 -> 0
				SetPair(false, false, false, false);
				for (int b = 0; b < w; b++)
					Assert.AreEqual(PinStateValue.LOGIC_LOW, sim.OutputPins[0].State.GetTristatedValue(b), $"w={w} 0+0 bit {b}");

				// 1 + 0 -> not disconnected (driven 0 or 1)
				SetPair(true, false, false, false);
				for (int b = 0; b < w; b++)
					Assert.AreNotEqual(PinStateValue.LOGIC_DISCONNECTED, sim.OutputPins[0].State.GetTristatedValue(b), $"w={w} 1+0 bit {b}");
			}
		}

		[Test]
		public void Builtins_IndividualSemantics()
		{
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);
			string triName = ChipTypeHelper.GetName(ChipType.TriStateBuffer);
			string detName = ChipTypeHelper.GetName(ChipType.Detector);
			string pulseName = ChipTypeHelper.GetName(ChipType.Pulse);
			string clkName = ChipTypeHelper.GetName(ChipType.Clock);
			string constName = ChipTypeHelper.GetName(ChipType.Constant_8Bit);
			string romName = ChipTypeHelper.GetName(ChipType.Rom_256x16);
			string ramName = ChipTypeHelper.GetName(ChipType.dev_Ram_8Bit);
			string eepromName = ChipTypeHelper.GetName(ChipType.EEPROM_256x16);

			// NAND
			var nandTop = TestCircuitHelper.MakeCustomChip("T_NAND",
				new[] { TestCircuitHelper.Pin("B", 1, 1), TestCircuitHelper.Pin("A", 2, 1) },
				new[] { TestCircuitHelper.Pin("O", 3, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 10) },
				new[] { TestCircuitHelper.Wire(1, 0, 10, 0), TestCircuitHelper.Wire(2, 0, 10, 1), TestCircuitHelper.Wire(10, 2, 3, 0) });
			var nandChip = TestCircuitHelper.BuildAndSettle(nandTop, library);
			(int a, int b, uint expect)[] nandTable = { (0, 0, 1), (0, 1, 1), (1, 0, 1), (1, 1, 0) };
			foreach (var row in nandTable)
			{
				TestCircuitHelper.SetPinValue(nandChip.InputPins[0], (ulong)row.a);
				TestCircuitHelper.SetPinValue(nandChip.InputPins[1], (ulong)row.b);
				TestCircuitHelper.StepMany(nandChip, 1);
				Assert.AreEqual(row.expect, nandChip.OutputPins[0].State.GetShort());
			}

			// TriStateBuffer: (in, enable) -> out
			var triTop = TestCircuitHelper.MakeCustomChip("T_TRI",
				new[] { TestCircuitHelper.Pin("D", 1, 1), TestCircuitHelper.Pin("E", 2, 1) },
				new[] { TestCircuitHelper.Pin("O", 3, 1) },
				new[] { TestCircuitHelper.Sub(triName, 10) },
				new[] { TestCircuitHelper.Wire(1, 0, 10, 0), TestCircuitHelper.Wire(2, 0, 10, 1), TestCircuitHelper.Wire(10, 2, 3, 0) });
			var triSim = TestCircuitHelper.BuildAndSettle(triTop, library);
			TestCircuitHelper.SetPinValue(triSim.InputPins[0], 1); TestCircuitHelper.SetPinValue(triSim.InputPins[1], 1);
			TestCircuitHelper.StepMany(triSim, 2);
			Assert.AreEqual("1:0", TestCircuitHelper.FormatPinState(in triSim.OutputPins[0].State));
			TestCircuitHelper.SetPinValue(triSim.InputPins[0], 0); TestCircuitHelper.SetPinValue(triSim.InputPins[1], 1);
			TestCircuitHelper.StepMany(triSim, 2);
			Assert.AreEqual("0:0", TestCircuitHelper.FormatPinState(in triSim.OutputPins[0].State));
			TestCircuitHelper.SetPinValue(triSim.InputPins[0], 1); TestCircuitHelper.SetPinValue(triSim.InputPins[1], 0);
			TestCircuitHelper.StepMany(triSim, 2);
			Assert.AreEqual("0:1", TestCircuitHelper.FormatPinState(in triSim.OutputPins[0].State));

			// Detector: (in) -> (low, high, disconnected)
			var detDesc = library.GetChipDescription(detName);
			var detTop = TestCircuitHelper.MakeCustomChip("T_DET",
				new[] { TestCircuitHelper.Pin("I", 1, 1) },
				new[]
				{
					TestCircuitHelper.Pin("L", 2, 1),
					TestCircuitHelper.Pin("H", 3, 1),
					TestCircuitHelper.Pin("Z", 4, 1)
				},
				new[] { TestCircuitHelper.Sub(detName, 10) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, detDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(10, detDesc.OutputPins[0].ID, 2, 0),
					TestCircuitHelper.Wire(10, detDesc.OutputPins[1].ID, 3, 0),
					TestCircuitHelper.Wire(10, detDesc.OutputPins[2].ID, 4, 0),
				});
			var detSim = TestCircuitHelper.BuildAndSettle(detTop, library);
			TestCircuitHelper.SetPinValue(detSim.InputPins[0], 0, 0);
			TestCircuitHelper.StepMany(detSim, 2);
			Assert.AreEqual("1:0|0:1|0:1", TestCircuitHelper.SnapshotOutputs(detSim));
			TestCircuitHelper.SetPinValue(detSim.InputPins[0], 1, 0);
			TestCircuitHelper.StepMany(detSim, 2);
			Assert.AreEqual("0:1|1:0|0:1", TestCircuitHelper.SnapshotOutputs(detSim));
			TestCircuitHelper.SetPinValue(detSim.InputPins[0], 0, 1);
			TestCircuitHelper.StepMany(detSim, 2);
			Assert.AreEqual("0:1|0:1|1:0", TestCircuitHelper.SnapshotOutputs(detSim));

			// Pulse duration = 3
			var pulseDesc = library.GetChipDescription(pulseName);
			var pulseTop = TestCircuitHelper.MakeCustomChip("T_PULSE",
				new[] { TestCircuitHelper.Pin("I", 1, 1) },
				new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(pulseName, 10, new uint[] { 3, 0, 0 }) },
				new[] { TestCircuitHelper.Wire(1, 0, 10, pulseDesc.InputPins[0].ID), TestCircuitHelper.Wire(10, pulseDesc.OutputPins[0].ID, 2, 0) });
			var pulseSim = TestCircuitHelper.BuildAndSettle(pulseTop, library);
			TestCircuitHelper.SetPinValue(pulseSim.InputPins[0], 1);
			List<string> pOuts = new();
			for (int i = 0; i < 5; i++)
			{
				TestCircuitHelper.StepMany(pulseSim, 1);
				pOuts.Add(TestCircuitHelper.SnapshotOutputs(pulseSim));
			}
			Assert.AreEqual("1:0,1:0,1:0,0:0,0:0", string.Join(",", pOuts));

			// Clock stepsPerClockTransition = 2
			var clkDesc = library.GetChipDescription(clkName);
			var clkTop = TestCircuitHelper.MakeCustomChip("T_CLK",
				Array.Empty<PinDescription>(),
				new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(clkName, 10) },
				new[] { TestCircuitHelper.Wire(10, clkDesc.OutputPins[0].ID, 2, 0) });
			Simulator.Reset();
			Simulator.stepsPerClockTransition = 2;
			var clkSim = Simulator.BuildSimChip(clkTop, library);
			List<string> cOuts = new();
			for (int i = 0; i < 6; i++)
			{
				TestCircuitHelper.StepMany(clkSim, 1);
				cOuts.Add(TestCircuitHelper.SnapshotOutputs(clkSim));
			}
			Assert.AreEqual("1:0,0:0,0:0,1:0,1:0,0:0", string.Join(",", cOuts));
			Simulator.stepsPerClockTransition = 1;

			// Constant_8Bit
			var constDesc = library.GetChipDescription(constName);
			var constTop = TestCircuitHelper.MakeCustomChip("T_CONST",
				Array.Empty<PinDescription>(),
				new[] { TestCircuitHelper.Pin("O", 2, 8) },
				new[] { TestCircuitHelper.Sub(constName, 10, new uint[] { 0xA7 }) },
				new[] { TestCircuitHelper.Wire(10, constDesc.OutputPins[0].ID, 2, 0) });
			var constSim = TestCircuitHelper.BuildAndSettle(constTop, library);
			TestCircuitHelper.StepMany(constSim, 1);
			Assert.AreEqual("A7:0", TestCircuitHelper.SnapshotOutputs(constSim));

			// ROM 256x16
			var romDesc = library.GetChipDescription(romName);
			uint[] romData = new uint[256];
			romData[42] = 0x1234;
			var romTop = TestCircuitHelper.MakeCustomChip("T_ROM",
				new[] { TestCircuitHelper.Pin("A", 1, 8) },
				new[] { TestCircuitHelper.Pin("HI", 2, 8), TestCircuitHelper.Pin("LO", 3, 8) },
				new[] { TestCircuitHelper.Sub(romName, 10, romData) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, romDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(10, romDesc.OutputPins[0].ID, 2, 0),
					TestCircuitHelper.Wire(10, romDesc.OutputPins[1].ID, 3, 0),
				});
			var romSim = TestCircuitHelper.BuildAndSettle(romTop, library);
			TestCircuitHelper.SetPinValue(romSim.InputPins[0], 42);
			TestCircuitHelper.StepMany(romSim, 2);
			Assert.AreEqual("12:0|34:0", TestCircuitHelper.SnapshotOutputs(romSim));

			// EEPROM 256x16
			var eepDesc = library.GetChipDescription(eepromName);
			uint[] eepData = new uint[257];
			var eepTop = TestCircuitHelper.MakeCustomChip("T_EEP",
				new[]
				{
					TestCircuitHelper.Pin("A", 1, 8),
					TestCircuitHelper.Pin("DHI", 2, 8),
					TestCircuitHelper.Pin("DLO", 3, 8),
					TestCircuitHelper.Pin("W", 4, 1),
					TestCircuitHelper.Pin("C", 5, 1),
				},
				new[] { TestCircuitHelper.Pin("HI", 6, 8), TestCircuitHelper.Pin("LO", 7, 8) },
				new[] { TestCircuitHelper.Sub(eepromName, 10, eepData) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, eepDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(2, 0, 10, eepDesc.InputPins[1].ID),
					TestCircuitHelper.Wire(3, 0, 10, eepDesc.InputPins[2].ID),
					TestCircuitHelper.Wire(4, 0, 10, eepDesc.InputPins[3].ID),
					TestCircuitHelper.Wire(5, 0, 10, eepDesc.InputPins[4].ID),
					TestCircuitHelper.Wire(10, eepDesc.OutputPins[0].ID, 6, 0),
					TestCircuitHelper.Wire(10, eepDesc.OutputPins[1].ID, 7, 0),
				});
			var eepSim = TestCircuitHelper.BuildAndSettle(eepTop, library);
			TestCircuitHelper.SetPinValue(eepSim.InputPins[0], 9);
			TestCircuitHelper.SetPinValue(eepSim.InputPins[1], 0xBE);
			TestCircuitHelper.SetPinValue(eepSim.InputPins[2], 0xEF);
			TestCircuitHelper.SetPinValue(eepSim.InputPins[3], 1);
			TestCircuitHelper.SetPinValue(eepSim.InputPins[4], 0);
			TestCircuitHelper.StepMany(eepSim, 2);
			TestCircuitHelper.SetPinValue(eepSim.InputPins[4], 1);
			TestCircuitHelper.StepMany(eepSim, 2);
			Assert.AreEqual("BE:0|EF:0", TestCircuitHelper.SnapshotOutputs(eepSim));

			// dev_Ram_8Bit
			var ramDesc = library.GetChipDescription(ramName);
			var ramTop = TestCircuitHelper.MakeCustomChip("T_RAM",
				new[]
				{
					TestCircuitHelper.Pin("A", 1, 8),
					TestCircuitHelper.Pin("D", 2, 8),
					TestCircuitHelper.Pin("W", 3, 1),
					TestCircuitHelper.Pin("R", 4, 1),
					TestCircuitHelper.Pin("C", 5, 1),
				},
				new[] { TestCircuitHelper.Pin("O", 6, 8) },
				new[] { TestCircuitHelper.Sub(ramName, 10) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, ramDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(2, 0, 10, ramDesc.InputPins[1].ID),
					TestCircuitHelper.Wire(3, 0, 10, ramDesc.InputPins[2].ID),
					TestCircuitHelper.Wire(4, 0, 10, ramDesc.InputPins[3].ID),
					TestCircuitHelper.Wire(5, 0, 10, ramDesc.InputPins[4].ID),
					TestCircuitHelper.Wire(10, ramDesc.OutputPins[0].ID, 6, 0),
				});
			var ramSim = TestCircuitHelper.BuildAndSettle(ramTop, library);
			TestCircuitHelper.SetPinValue(ramSim.InputPins[0], 3);
			TestCircuitHelper.SetPinValue(ramSim.InputPins[1], 0x77);
			TestCircuitHelper.SetPinValue(ramSim.InputPins[2], 1);
			TestCircuitHelper.SetPinValue(ramSim.InputPins[4], 0);
			TestCircuitHelper.StepMany(ramSim, 2);
			TestCircuitHelper.SetPinValue(ramSim.InputPins[4], 1);
			TestCircuitHelper.StepMany(ramSim, 2);
			Assert.AreEqual("77:0", TestCircuitHelper.SnapshotOutputs(ramSim));
			TestCircuitHelper.SetPinValue(ramSim.InputPins[2], 0);
			TestCircuitHelper.SetPinValue(ramSim.InputPins[3], 1); // reset
			TestCircuitHelper.SetPinValue(ramSim.InputPins[4], 0);
			TestCircuitHelper.StepMany(ramSim, 2);
			TestCircuitHelper.SetPinValue(ramSim.InputPins[4], 1);
			TestCircuitHelper.StepMany(ramSim, 2);
			Assert.AreEqual("0:0", TestCircuitHelper.SnapshotOutputs(ramSim));
		}

		[Test]
		public void LutCaching_BasicEdgeCases()
		{
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);

			// 0 inputs, 0 outputs
			var empty = TestCircuitHelper.MakeCustomChip("LUT_0_0", null, null, null, null);
			var emptySim = TestCircuitHelper.BuildAndSettle(empty, library);
			Assert.IsTrue(emptySim.CanCache());

			// 12 inputs (auto-cached) -> output is NAND of first 2
			var ins12 = Enumerable.Range(0, 12).Select(i => TestCircuitHelper.Pin($"I{i}", 100 + i, 1)).ToArray();
			var c12 = TestCircuitHelper.MakeCustomChip("LUT_12", ins12, new[] { TestCircuitHelper.Pin("O", 200, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 10) },
				new[]
				{
					TestCircuitHelper.Wire(100, 0, 10, 0),
					TestCircuitHelper.Wire(101, 0, 10, 1),
					TestCircuitHelper.Wire(10, 2, 200, 0),
				}, shouldBeCached: false);
			var top12 = TestCircuitHelper.MakeCustomChip("TOP_12", ins12, new[] { TestCircuitHelper.Pin("O", 200, 1) },
				new[] { TestCircuitHelper.Sub("LUT_12", 1) },
				ins12.Select(p => TestCircuitHelper.Wire(p.ID, 0, 1, p.ID)).Concat(new[] { TestCircuitHelper.Wire(1, 200, 200, 0) }).ToArray());
			library.NotifyChipSaved(c12);
			var sim12 = TestCircuitHelper.BuildAndSettle(top12, library);
			Assert.IsTrue(sim12.SubChips[0].CanCache());
			// Tristated input falls back to StepChip
			TestCircuitHelper.SetPinValue(sim12.InputPins[0], 0, 1);
			TestCircuitHelper.SetPinValue(sim12.InputPins[1], 1, 0);
			TestCircuitHelper.StepMany(sim12, 2);
			Assert.AreEqual("1:0", TestCircuitHelper.SnapshotOutputs(sim12));

			// 13 inputs (shouldBeCached false vs true)
			var ins13 = Enumerable.Range(0, 13).Select(i => TestCircuitHelper.Pin($"I{i}", 100 + i, 1)).ToArray();
			var c13No = TestCircuitHelper.MakeCustomChip("LUT_13_NO", ins13, new[] { TestCircuitHelper.Pin("O", 200, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 1) },
				new[] { TestCircuitHelper.Wire(100, 0, 1, 0), TestCircuitHelper.Wire(101, 0, 1, 1), TestCircuitHelper.Wire(1, 2, 200, 0) },
				shouldBeCached: false);
			var c13Yes = TestCircuitHelper.MakeCustomChip("LUT_13_YES", ins13, new[] { TestCircuitHelper.Pin("O", 200, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 1) },
				new[] { TestCircuitHelper.Wire(100, 0, 1, 0), TestCircuitHelper.Wire(101, 0, 1, 1), TestCircuitHelper.Wire(1, 2, 200, 0) },
				shouldBeCached: true);
			Assert.IsFalse(Simulator.BuildSimChip(c13No, library).CanCache());
			Assert.IsTrue(Simulator.BuildSimChip(c13Yes, library).CanCache());

			// 17-bit output pin -> must NOT cache
			var c17 = TestCircuitHelper.MakeCustomChip("LUT_17BIT",
				new[] { TestCircuitHelper.Pin("I", 1, 17) },
				new[] { TestCircuitHelper.Pin("O", 2, 17) },
				Array.Empty<SubChipDescription>(),
				new[] { TestCircuitHelper.Wire(1, 0, 2, 0) },
				shouldBeCached: true);
			Assert.IsFalse(Simulator.BuildSimChip(c17, library).CanCache());

			// Cyclic SR latch (two NANDs) -> must NOT cache
			var sr = TestCircuitHelper.MakeCustomChip("LUT_SR",
				new[] { TestCircuitHelper.Pin("S", 1, 1), TestCircuitHelper.Pin("R", 2, 1) },
				new[] { TestCircuitHelper.Pin("Q", 3, 1), TestCircuitHelper.Pin("NQ", 4, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 10), TestCircuitHelper.Sub(nandName, 11) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, 0),
					TestCircuitHelper.Wire(11, 2, 10, 1),
					TestCircuitHelper.Wire(10, 2, 11, 0),
					TestCircuitHelper.Wire(2, 0, 11, 1),
					TestCircuitHelper.Wire(10, 2, 3, 0),
					TestCircuitHelper.Wire(11, 2, 4, 0),
				}, shouldBeCached: true);
			Assert.IsFalse(Simulator.BuildSimChip(sr, library).CanCache());

			// Fan-in > 1 on subchip input pin -> must NOT cache
			var fanInSub = TestCircuitHelper.MakeCustomChip("LUT_FANIN_SUB",
				new[] { TestCircuitHelper.Pin("A", 1, 1), TestCircuitHelper.Pin("B", 2, 1) },
				new[] { TestCircuitHelper.Pin("O", 3, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 10) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, 0),
					TestCircuitHelper.Wire(2, 0, 10, 0),
					TestCircuitHelper.Wire(10, 2, 3, 0)
				}, shouldBeCached: true);
			Assert.IsFalse(Simulator.BuildSimChip(fanInSub, library).CanCache());

			// Fan-in > 1 on chip output pin -> must NOT cache
			var fanInOut = TestCircuitHelper.MakeCustomChip("LUT_FANIN_OUT",
				new[] { TestCircuitHelper.Pin("A", 1, 1), TestCircuitHelper.Pin("B", 2, 1) },
				new[] { TestCircuitHelper.Pin("O", 3, 1) },
				Array.Empty<SubChipDescription>(),
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 3, 0),
					TestCircuitHelper.Wire(2, 0, 3, 0),
				}, shouldBeCached: true);
			Assert.IsFalse(Simulator.BuildSimChip(fanInOut, library).CanCache());
		}

		[Test]
		public void LutCaching_T1BoundsIdCollisionAndDisplays()
		{
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);

			// 25 inputs with shouldBeCached=true -> must NOT allocate / must return false
			var ins25 = Enumerable.Range(0, 25).Select(i => TestCircuitHelper.Pin($"I{i}", 100 + i, 1)).ToArray();
			var c25 = TestCircuitHelper.MakeCustomChip("LUT_25", ins25, new[] { TestCircuitHelper.Pin("O", 200, 1) },
				null, null, shouldBeCached: true);
			Assert.IsFalse(Simulator.BuildSimChip(c25, library).CanCache(), "25-input chip must not cache");

			// 32 inputs with shouldBeCached=true -> must NOT shift-wrap
			var ins32 = Enumerable.Range(0, 32).Select(i => TestCircuitHelper.Pin($"I{i}", 100 + i, 1)).ToArray();
			var c32 = TestCircuitHelper.MakeCustomChip("LUT_32", ins32, new[] { TestCircuitHelper.Pin("O", 200, 1) },
				null, null, shouldBeCached: true);
			Assert.IsFalse(Simulator.BuildSimChip(c32, library).CanCache(), "32-input chip must not cache");

			// 24 inputs with 64 outputs -> exceeds byte budget, must NOT cache
			var ins24 = Enumerable.Range(0, 24).Select(i => TestCircuitHelper.Pin($"I{i}", 100 + i, 1)).ToArray();
			var outs64 = Enumerable.Range(0, 64).Select(i => TestCircuitHelper.Pin($"O{i}", 300 + i, 1)).ToArray();
			var c24x64 = TestCircuitHelper.MakeCustomChip("LUT_24x64", ins24, outs64, null, null, shouldBeCached: true);
			Assert.IsFalse(Simulator.BuildSimChip(c24x64, library).CanCache(), "24-input 64-output chip must not cache");
			Assert.IsFalse(SimChip.TryEstimateLutByteSize(24, 64, out _));
			Assert.IsTrue(SimChip.TryEstimateLutByteSize(24, 2, out long bytes24x2));
			Assert.AreEqual(128L * 1024 * 1024, bytes24x2);

			// Subchip ID colliding with parent chip ID must NOT trigger false cycle detection
			var childSameId = TestCircuitHelper.MakeCustomChip("LUT_ID_COLLIDE",
				new[] { TestCircuitHelper.Pin("A", 10, 1), TestCircuitHelper.Pin("B", 11, 1) },
				new[] { TestCircuitHelper.Pin("O", 12, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 1) },
				new[] { TestCircuitHelper.Wire(10, 0, 1, 0), TestCircuitHelper.Wire(11, 0, 1, 1), TestCircuitHelper.Wire(1, 2, 12, 0) });
			library.NotifyChipSaved(childSameId);
			var parentSameId = TestCircuitHelper.MakeCustomChip("TOP_ID_COLLIDE",
				new[] { TestCircuitHelper.Pin("A", 10, 1), TestCircuitHelper.Pin("B", 11, 1) },
				new[] { TestCircuitHelper.Pin("O", 12, 1) },
				new[] { TestCircuitHelper.Sub("LUT_ID_COLLIDE", 1) },
				new[] { TestCircuitHelper.Wire(10, 0, 1, 10), TestCircuitHelper.Wire(11, 0, 1, 11), TestCircuitHelper.Wire(1, 12, 12, 0) });
			var simCollide = TestCircuitHelper.BuildAndSettle(parentSameId, library);
			Assert.IsTrue(simCollide.SubChips[0].CanCache(), "Subchip ID colliding with parent ID must still be cacheable");
			TestCircuitHelper.SetPinValue(simCollide.InputPins[0], 1);
			TestCircuitHelper.SetPinValue(simCollide.InputPins[1], 1);
			TestCircuitHelper.StepMany(simCollide, 2);
			Assert.AreEqual("0:0", TestCircuitHelper.SnapshotOutputs(simCollide));

			// Touch RGB displays must NOT be cacheable
			string touchName = ChipTypeHelper.GetName(ChipType.DisplayRGBTouch);
			string touch8Name = ChipTypeHelper.GetName(ChipType.DisplayRGBTouch8BitColor);
			var wrapTouch = TestCircuitHelper.MakeCustomChip("WRAP_TOUCH", null, null, new[] { TestCircuitHelper.Sub(touchName, 1) }, null);
			var wrapTouch8 = TestCircuitHelper.MakeCustomChip("WRAP_TOUCH8", null, null, new[] { TestCircuitHelper.Sub(touch8Name, 1) }, null);
			Assert.IsFalse(Simulator.BuildSimChip(wrapTouch, library).CanCache(), "DisplayRGBTouch wrapper must not cache");
			Assert.IsFalse(Simulator.BuildSimChip(wrapTouch8, library).CanCache(), "DisplayRGBTouch8BitColor wrapper must not cache");

			// 0-output combinational chip caches cleanly without throwing
			var zeroOut = TestCircuitHelper.MakeCustomChip("LUT_ZERO_OUT",
				new[] { TestCircuitHelper.Pin("A", 1, 1) }, null, null, null);
			library.NotifyChipSaved(zeroOut);
			var zeroTop = TestCircuitHelper.MakeCustomChip("TOP_ZERO_OUT",
				new[] { TestCircuitHelper.Pin("A", 1, 1) }, null,
				new[] { TestCircuitHelper.Sub("LUT_ZERO_OUT", 2) },
				new[] { TestCircuitHelper.Wire(1, 0, 2, 1) });
			var zeroSim = TestCircuitHelper.BuildAndSettle(zeroTop, library);
			TestCircuitHelper.StepMany(zeroSim, 2);
			Assert.IsTrue(SimChip.TryGetCachedLut("LUT_ZERO_OUT", out var zLut));
			Assert.AreEqual(0, zLut.OutputPinCount);

			// Invalidating child + ancestor removes both from static cache
			SimChip.InvalidateCombinationalCache("LUT_ID_COLLIDE", new[] { "LUT_ZERO_OUT" });
			Assert.IsFalse(SimChip.TryGetCachedLut("LUT_ID_COLLIDE", out _));
			Assert.IsFalse(SimChip.TryGetCachedLut("LUT_ZERO_OUT", out _));
		}

		[Test]
		public void WidePins_ZeroAllocAndNoAliasing()
		{
			// 256-bit merge -> bus (with conflict) -> split must allocate 0 B across 1,000 steps
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomMergeChip("ZA_M256", 64, 256));
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomBusChip("ZA_B256", 256));
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomSplitChip("ZA_S256", 256, 64));
			var ins = Enumerable.Range(0, 4).Select(i => TestCircuitHelper.Pin($"I{i}", 10 + i, 64)).ToArray();
			var outs = Enumerable.Range(0, 4).Select(i => TestCircuitHelper.Pin($"O{i}", 20 + i, 64)).ToArray();
			var wires = new List<WireDescription>();
			for (int i = 0; i < 4; i++)
			{
				wires.Add(TestCircuitHelper.Wire(10 + i, 0, 1, i));
				wires.Add(TestCircuitHelper.Wire(3, i + 1, 20 + i, 0));
			}
			wires.Add(TestCircuitHelper.Wire(1, 4, 2, 0));
			wires.Add(TestCircuitHelper.Wire(1, 4, 2, 0));
			wires.Add(TestCircuitHelper.Wire(2, 1, 3, 0));
			var top256 = TestCircuitHelper.MakeCustomChip("ZA_TOP256", ins, outs, new[]
			{
				TestCircuitHelper.Sub("ZA_M256", 1),
				TestCircuitHelper.Sub("ZA_B256", 2),
				TestCircuitHelper.Sub("ZA_S256", 3),
			}, wires.ToArray());

			SimChip sim = Simulator.BuildSimChip(top256, library);
			SimAudio audio = new();
			TestCircuitHelper.StepMany(sim, 3, audio); // warmup
			long allocBefore = GC.GetAllocatedBytesForCurrentThread();
			TestCircuitHelper.StepMany(sim, 1000, audio);
			long allocAfter = GC.GetAllocatedBytesForCurrentThread();
			Assert.AreEqual(0L, allocAfter - allocBefore, "256-bit merge/bus/split/conflict must allocate 0 B/step");

			// No-aliasing check: 128-bit source pin driving a conflicting target must remain unchanged
			var aliasTop = TestCircuitHelper.MakeCustomChip("ALIAS_128",
				new[] { TestCircuitHelper.Pin("A", 1, 128), TestCircuitHelper.Pin("B", 2, 128) },
				new[] { TestCircuitHelper.Pin("O", 3, 128) },
				Array.Empty<SubChipDescription>(),
				new[] { TestCircuitHelper.Wire(1, 0, 3, 0), TestCircuitHelper.Wire(2, 0, 3, 0) });
			SimChip aliasSim = Simulator.BuildSimChip(aliasTop, library);
			TestCircuitHelper.SetPinWide(ref aliasSim.InputPins[0].State, new[] { 0x1122334455667788UL, 0x99AABBCCDDEEFF00UL }, new[] { 0UL, 0UL });
			TestCircuitHelper.SetPinWide(ref aliasSim.InputPins[1].State, new[] { 0UL, 0UL }, new[] { 0UL, 0UL });
			string origA = TestCircuitHelper.FormatPinState(in aliasSim.InputPins[0].State);
			TestCircuitHelper.StepMany(aliasSim, 10, audio);
			Assert.AreEqual(origA, TestCircuitHelper.FormatPinState(in aliasSim.InputPins[0].State), "Source pin BigWords must not alias target");
			Assert.IsFalse(ReferenceEquals(aliasSim.InputPins[0].State.BigWords, aliasSim.OutputPins[0].State.BigWords));

			// Verify MakeFromValueAndFlags & IsValueBiggerThanInt & 1-bit GetTristatedValue
			PinStateValue ps1 = default;
			ps1.MakeFromValueAndFlags((PinBitCount)1, 1, 0);
			Assert.AreEqual((ushort)PinStateValue.LOGIC_HIGH, ps1.GetTristatedValue(0));
			ps1.MakeFromValueAndFlags((PinBitCount)1, 0, 1);
			Assert.AreEqual((ushort)PinStateValue.LOGIC_DISCONNECTED, ps1.GetTristatedValue(0));
			PinStateValue ps64 = default;
			ps64.MakeFromPinBitCount((PinBitCount)64);
			TestCircuitHelper.SetPinWide(ref ps64, new[] { 1UL << 32 }, new[] { 0UL });
			Assert.IsTrue(ps64.IsValueBiggerThanInt(), "2^32 must report bigger than uint32");
		}

		[Test]
		public void WireInstance_BitWiresVisibleCount()
		{
			(int bits, int expected)[] cases =
			{
				(1, 1), (8, 8), (64, 64), (72, 9),
				(512, 64), (4096, 64), (8192, 16), (65024, 127)
			};

			foreach (var (bits, expected) in cases)
			{
				PinBitCount bc = (PinBitCount)bits;
				Assert.AreEqual(expected, SubChipInstance.GetVisibleBitWireCount(bc), $"bits={bits}");
				DevPinInstance src = new(TestCircuitHelper.Pin("IN", 1, bits), true);
				DevPinInstance dst = new(TestCircuitHelper.Pin("OUT", 2, bits), false);
				WireInstance wire = new(
					new WireInstance.ConnectionInfo { pin = src.Pin },
					new WireInstance.ConnectionInfo { pin = dst.Pin },
					new[] { Vector2.zero, Vector2.right, new Vector2(1, 1) }, 0);
				Assert.AreEqual(expected, wire.BitWires.Length, $"BitWires.Length for bits={bits}");
				DLS.Graphics.WireLayoutHelper.CreateMultiBitWireLayout(wire.BitWires, wire, 0.03f);
				for (int i = 0; i < wire.BitWires.Length; i++)
				{
					Assert.AreEqual(3, wire.BitWires[i].Points.Length);
				}
			}
		}

		[Test]
		public void DevChipInstance_WireAddDeleteUndoRedo()
		{
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);
			var nandDesc = library.GetChipDescription(nandName);
			DevChipInstance devChip = new();
			devChip.SetSimChip(new SimChip());

			SubChipInstance s1 = new(nandDesc, TestCircuitHelper.Sub(nandName, 1));
			SubChipInstance s2 = new(nandDesc, TestCircuitHelper.Sub(nandName, 2));
			SubChipInstance s3 = new(nandDesc, TestCircuitHelper.Sub(nandName, 3));
			devChip.AddNewSubChip(s1, true);
			devChip.AddNewSubChip(s2, true);
			devChip.AddNewSubChip(s3, true);

			WireInstance w1 = new(
				new WireInstance.ConnectionInfo { pin = s1.OutputPins[0] },
				new WireInstance.ConnectionInfo { pin = s2.InputPins[0] },
				new[] { Vector2.zero, Vector2.right }, 0);
			devChip.AddWire(w1, true);
			devChip.UndoController.RecordAddWire(w1);

			Assert.AreEqual(1, devChip.Wires.Count);
			devChip.UndoController.TryUndo();
			Assert.AreEqual(0, devChip.Wires.Count);
			devChip.UndoController.TryRedo();
			Assert.AreEqual(1, devChip.Wires.Count);

			// Delete unbranched wire (uses null fullWireStateBeforeDelete) & undo
			WireInstance activeWire = devChip.Wires[0];
			devChip.UndoController.RecordDeleteWire(activeWire);
			devChip.DeleteWire(activeWire);
			Assert.AreEqual(0, devChip.Wires.Count);
			devChip.UndoController.TryUndo();
			Assert.AreEqual(1, devChip.Wires.Count);

			// Delete element with NO wires & undo
			devChip.UndoController.RecordDeleteElements(new List<IMoveable> { s3 });
			devChip.DeleteSubChip(s3);
			Assert.AreEqual(2, devChip.Elements.Count);
			devChip.UndoController.TryUndo();
			Assert.AreEqual(3, devChip.Elements.Count);

			// Sparse move undo/redo
			s1.MoveStartPosition = Vector2.zero;
			s1.Position = new Vector2(2f, 3f);
			devChip.UndoController.RecordMoveElements(new List<IMoveable> { s1 });
			devChip.UndoController.TryUndo();
			Assert.AreEqual(Vector2.zero, s1.Position);
			devChip.UndoController.TryRedo();
			Assert.AreEqual(new Vector2(2f, 3f), s1.Position);

			// History cap at MaxUndoHistory (push 200 moves)
			devChip.UndoController.Clear();
			for (int i = 0; i < 200; i++)
			{
				s1.MoveStartPosition = new Vector2(i, 0);
				s1.Position = new Vector2(i + 1, 0);
				devChip.UndoController.RecordMoveElements(new List<IMoveable> { s1 });
			}
			Assert.AreEqual(UndoController.MaxUndoHistory, devChip.UndoController.HistoryCount);
			for (int i = 0; i < UndoController.MaxUndoHistory; i++)
				devChip.UndoController.TryUndo();
			Assert.AreEqual(new Vector2(200 - UndoController.MaxUndoHistory, 0), s1.Position);
			devChip.UndoController.TryUndo(); // 65th is a no-op
			Assert.AreEqual(new Vector2(200 - UndoController.MaxUndoHistory, 0), s1.Position);

			// Redo truncation on new record
			devChip.UndoController.TryRedo();
			s1.MoveStartPosition = s1.Position;
			s1.Position = new Vector2(999, 0);
			devChip.UndoController.RecordMoveElements(new List<IMoveable> { s1 });
			devChip.UndoController.TryRedo(); // nothing left to redo
			Assert.AreEqual(new Vector2(999, 0), s1.Position);
		}

		[Test]
		public void LargeGraph_BuildAndReorderStress()
		{
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);
			string clkName = ChipTypeHelper.GetName(ChipType.Clock);

			// 1 clock driving 2,000 NANDs arranged as 1,000 SR latches (exercises two-pass wiring + StepChipReorderFast cycle pools)
			const int latchCount = 1000;
			var subs = new SubChipDescription[1 + latchCount * 2];
			var wires = new List<WireDescription>(latchCount * 6);
			subs[0] = TestCircuitHelper.Sub(clkName, 1);

			for (int i = 0; i < latchCount; i++)
			{
				int a = 10 + i * 2;
				int b = a + 1;
				subs[1 + i * 2] = TestCircuitHelper.Sub(nandName, a);
				subs[2 + i * 2] = TestCircuitHelper.Sub(nandName, b);
				wires.Add(TestCircuitHelper.Wire(1, 0, a, 0));
				wires.Add(TestCircuitHelper.Wire(1, 0, b, 1));
				wires.Add(TestCircuitHelper.Wire(a, 2, b, 0));
				wires.Add(TestCircuitHelper.Wire(b, 2, a, 1));
			}

			var big = TestCircuitHelper.MakeCustomChip("STRESS_2001", null, null, subs, wires.ToArray());
			var sw = System.Diagnostics.Stopwatch.StartNew();
			SimChip sim = Simulator.BuildSimChip(big, library);
			long buildMs = sw.ElapsedMilliseconds;
			sw.Restart();
			TestCircuitHelper.StepMany(sim, 2);
			long stepMs = sw.ElapsedMilliseconds;
			TestContext.WriteLine($"2001-subchip 1000-latch: build={buildMs} ms, reorder+step={stepMs} ms");

			Assert.IsTrue(sim.TryGetSubChipFromID(10 + 999 * 2).success);
			Assert.IsFalse(sim.TryGetSubChipFromID(999999).success);
			Assert.AreEqual(latchCount * 2, sim.GetSubChipFromID(1).OutputPins[0].ConnectedTargetPins.Length);
		}

		[Test]
		public void PinInstance_ConnectedWireCountTracking()
		{
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);
			var nandDesc = library.GetChipDescription(nandName);
			DevChipInstance devChip = new();
			devChip.SetSimChip(new SimChip());

			SubChipInstance s1 = new(nandDesc, TestCircuitHelper.Sub(nandName, 1));
			SubChipInstance s2 = new(nandDesc, TestCircuitHelper.Sub(nandName, 2));
			devChip.AddNewSubChip(s1, true);
			devChip.AddNewSubChip(s2, true);

			void AssertCountsMatchWires()
			{
				foreach (IMoveable el in devChip.Elements)
				{
					if (el is not SubChipInstance sc) continue;
					foreach (PinInstance p in sc.AllPins)
					{
						int actual = devChip.Wires.Count(w =>
							PinAddress.Equals(w.SourcePin.Address, p.Address) ||
							PinAddress.Equals(w.TargetPin.Address, p.Address));
						Assert.AreEqual(actual, p.ConnectedWireCount, $"Pin {p.Address.PinOwnerID}:{p.Address.PinID}");
						Assert.AreEqual(actual > 0, p.IsConnected);
					}
				}
			}

			AssertCountsMatchWires();

			WireInstance w1 = new(
				new WireInstance.ConnectionInfo { pin = s1.OutputPins[0] },
				new WireInstance.ConnectionInfo { pin = s2.InputPins[0] },
				new[] { Vector2.zero, Vector2.right }, 0);
			WireInstance w2 = new(
				new WireInstance.ConnectionInfo { pin = s1.OutputPins[0] },
				new WireInstance.ConnectionInfo { pin = s2.InputPins[1] },
				new[] { Vector2.zero, Vector2.up }, 1);
			devChip.AddWire(w1, true);
			devChip.AddWire(w2, true);
			AssertCountsMatchWires();

			// ReplaceWire keeps counts exact
			WireInstance w1b = new(
				new WireInstance.ConnectionInfo { pin = s1.OutputPins[0] },
				new WireInstance.ConnectionInfo { pin = s2.InputPins[0] },
				new[] { Vector2.zero, new Vector2(2, 0) }, 0);
			devChip.ReplaceWire(0, w1b);
			AssertCountsMatchWires();

			// Cascading delete via DeleteSubChip
			devChip.UndoController.RecordDeleteElements(new List<IMoveable> { s2 });
			devChip.DeleteSubChip(s2);
			Assert.AreEqual(0, s1.OutputPins[0].ConnectedWireCount);
			AssertCountsMatchWires();

			// Undo restores wires and counts
			devChip.UndoController.TryUndo();
			AssertCountsMatchWires();
		}

		[Test]
		public void ClickableDisplaysInit_AndWireLayoutCache()
		{
			string toggleName = ChipTypeHelper.GetName(ChipType.Toggle);
			string buttonName = ChipTypeHelper.GetName(ChipType.Button);
			string touchName = ChipTypeHelper.GetName(ChipType.DisplayRGBTouch);
			string touch8Name = ChipTypeHelper.GetName(ChipType.DisplayRGBTouch8BitColor);

			var toggleOn = TestCircuitHelper.MakeCustomChip("T_TOGGLE_ON", null,
				new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(toggleName, 10, new uint[] { 1 }) },
				new[] { TestCircuitHelper.Wire(10, library.GetChipDescription(toggleName).OutputPins[0].ID, 2, 0) });
			var simToggle = TestCircuitHelper.BuildAndSettle(toggleOn, library);
			Assert.AreEqual("1:0", TestCircuitHelper.SnapshotOutputs(simToggle), "Toggle ON must drive HIGH without being rendered");

			var btnDesc = library.GetChipDescription(buttonName);
			var btnTop = TestCircuitHelper.MakeCustomChip("T_BTN", null,
				new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(buttonName, 10, new uint[] { 0 }) },
				new[] { TestCircuitHelper.Wire(10, btnDesc.OutputPins[0].ID, 2, 0) });
			var simBtn = TestCircuitHelper.BuildAndSettle(btnTop, library);
			Assert.AreEqual("0:0", TestCircuitHelper.SnapshotOutputs(simBtn), "Button must drive LOW without being rendered");

			var touchSim = Simulator.BuildSimChip(library.GetChipDescription(touchName), library);
			Assert.AreEqual(0u, touchSim.OutputPins[3].State.GetShort());
			Assert.AreEqual(0u, touchSim.OutputPins[4].State.GetShort());
			var touch8Sim = Simulator.BuildSimChip(library.GetChipDescription(touch8Name), library);
			Assert.AreEqual(0u, touch8Sim.OutputPins[3].State.GetShort());
			Assert.AreEqual(0u, touch8Sim.OutputPins[4].State.GetShort());

			// WireInstance layout dirty check
			DevPinInstance src = new(TestCircuitHelper.Pin("IN", 1, 8), true);
			DevPinInstance dst = new(TestCircuitHelper.Pin("OUT", 2, 8), false);
			WireInstance wire = new(
				new WireInstance.ConnectionInfo { pin = src.Pin },
				new WireInstance.ConnectionInfo { pin = dst.Pin },
				new[] { Vector2.zero, Vector2.right }, 0);
			Assert.IsTrue(wire.NeedsMultiBitLayoutRebuild(0.03f));
			DLS.Graphics.WireLayoutHelper.CreateMultiBitWireLayout(wire.BitWires, wire, 0.03f);
			Assert.IsFalse(wire.NeedsMultiBitLayoutRebuild(0.03f));
			Assert.IsTrue(wire.NeedsMultiBitLayoutRebuild(0.05f));
		}

		[Test]
		public void LazyLutSubtrees_CollapseAndExpand()
		{
			SimChip.ClearCombinationalCaches();
			Simulator.useCaching = true;
			var adder4Desc = library.GetChipDescription("ADDER-4");
			var subs = Enumerable.Range(0, 500).Select(i => TestCircuitHelper.Sub("ADDER-4", i + 1)).ToArray();
			var wires = new List<WireDescription>
			{
				TestCircuitHelper.Wire(1000, 0, 1, adder4Desc.InputPins[0].ID),
				TestCircuitHelper.Wire(1001, 0, 1, adder4Desc.InputPins[1].ID),
				TestCircuitHelper.Wire(1002, 0, 1, adder4Desc.InputPins[2].ID),
				TestCircuitHelper.Wire(1, adder4Desc.OutputPins[1].ID, 2000, 0),
				TestCircuitHelper.Wire(1, adder4Desc.OutputPins[0].ID, 2001, 0),
				TestCircuitHelper.Wire(1000, 0, 2, adder4Desc.InputPins[0].ID),
				TestCircuitHelper.Wire(1001, 0, 2, adder4Desc.InputPins[1].ID),
				TestCircuitHelper.Wire(1002, 0, 2, adder4Desc.InputPins[2].ID),
			};
			var top = TestCircuitHelper.MakeCustomChip("TOP_500_ADDER4",
				new[] { TestCircuitHelper.Pin("A", 1000, 4), TestCircuitHelper.Pin("B", 1001, 4), TestCircuitHelper.Pin("C", 1002, 1) },
				new[] { TestCircuitHelper.Pin("O", 2000, 4), TestCircuitHelper.Pin("CO", 2001, 1) },
				subs,
				wires.ToArray());

			long memBefore = GC.GetTotalMemory(true);
			SimChip sim = Simulator.BuildSimChip(top, library);
			long memAfter = GC.GetTotalMemory(true);
			var counts = TestCircuitHelper.CountSimChips(sim);
			TestContext.WriteLine($"500x ADDER-4 collapsed: totalSimChips={counts.totalChips}, memDelta={(memAfter - memBefore) / 1024.0:F1} KiB");
			Assert.AreEqual(501, counts.totalChips, "All 500 ADDER-4 instances must stay collapsed");
			SimChip inst1 = sim.GetSubChipFromID(1);
			SimChip inst2 = sim.GetSubChipFromID(2);
			Assert.IsFalse(inst1.SubChipsBuilt);
			Assert.IsFalse(inst2.SubChipsBuilt);

			// Normal input evaluates via LUT without expanding
			TestCircuitHelper.SetPinValue(sim.InputPins[0], 5);
			TestCircuitHelper.SetPinValue(sim.InputPins[1], 7);
			TestCircuitHelper.SetPinValue(sim.InputPins[2], 1);
			TestCircuitHelper.StepMany(sim, 3);
			Assert.AreEqual("D:0|0:0", TestCircuitHelper.SnapshotOutputs(sim));
			Assert.IsFalse(inst1.SubChipsBuilt);
			Assert.IsFalse(inst2.SubChipsBuilt);

			// Explicit EnsureSubChipsBuilt (View mode) expands instance #2 only
			inst2.EnsureSubChipsBuilt(library);
			Assert.IsTrue(inst2.SubChipsBuilt);
			Assert.Greater(inst2.SubChips.Length, 0);
			Assert.IsFalse(inst1.SubChipsBuilt, "Sibling instance #1 must remain collapsed");

			// Tristated input forces lazy expansion on instance #1
			TestCircuitHelper.SetPinValue(sim.InputPins[0], 0, 1);
			TestCircuitHelper.StepMany(sim, 4);
			Assert.IsTrue(inst1.SubChipsBuilt, "Z input must lazily expand instance #1");
		}

		static string FormatCompiledOutput(CompiledSim csim, int index)
		{
			int w = csim.RootOutputWidths[index];
			if (w <= 32)
			{
				csim.GetRootOutput(index, out uint val, out uint tri);
				return $"{val:X}:{tri:X}";
			}
			StringBuilder sbV = new((w + 3) / 4);
			StringBuilder sbT = new((w + 3) / 4);
			for (int nibble = (w - 1) / 4; nibble >= 0; nibble--)
			{
				int vN = 0, tN = 0;
				for (int j = 0; j < 4; j++)
				{
					int bit = nibble * 4 + j;
					if (bit >= w) continue;
					ushort tv = csim.GetRootOutputTristatedBit(index, bit);
					if (tv == PinStateValue.LOGIC_HIGH) vN |= 1 << j;
					else if (tv == PinStateValue.LOGIC_DISCONNECTED) tN |= 1 << j;
				}
				sbV.Append(vN.ToString("X"));
				sbT.Append(tN.ToString("X"));
			}
			return $"{sbV}:{sbT}";
		}

		static string SnapshotCompiledOutputs(CompiledSim csim)
		{
			StringBuilder sb = new();
			for (int i = 0; i < csim.RootOutputWidths.Length; i++)
			{
				if (i > 0) sb.Append('|');
				sb.Append(FormatCompiledOutput(csim, i));
			}
			return sb.ToString();
		}

		void AssertCompiledMatchesSimChip(string label, ChipDescription desc, int ticks, Action<int, SimChip, CompiledSim> setInputs, bool useLutCollapse = true, int stepsPerClock = 1)
		{
			Simulator.Reset();
			Simulator.stepsPerClockTransition = stepsPerClock;
			Simulator.useCaching = useLutCollapse;
			SimChip.ClearCombinationalCaches();

			SimChip sim = Simulator.BuildSimChip(desc, library);
			TestCircuitHelper.ZeroAllRamChips(sim);
			SimAudio simAudio = new();

			CompiledSim csim = CompiledSim.Compile(desc, library, useLutCollapse: useLutCollapse);
			csim.UseEventDriven = false;
			csim.ZeroAllRamChips();
			SimAudio compiledAudio = new();

			HashSet<string> excludedLuts = new(ChipDescription.NameComparer);
			for (int t = 0; t < ticks; t++)
			{
				setInputs?.Invoke(t, sim, csim);
				Simulator.RunSimulationStep(sim, Array.Empty<DevPinInstance>(), simAudio);
				compiledAudio.InitFrame();
				csim.Step(compiledAudio);
				if (useLutCollapse && csim.HasObservedLutTriState)
				{
					int prevCount = excludedLuts.Count;
					excludedLuts.UnionWith(csim.GetTriStateLutNames());
					if (excludedLuts.Count > prevCount)
					{
						TestContext.WriteLine($"[{label}] Recompiling without Z-fed LUT(s): {string.Join(", ", excludedLuts)}");
						Simulator.Reset();
						Simulator.stepsPerClockTransition = stepsPerClock;
						Simulator.useCaching = useLutCollapse;
						sim = Simulator.BuildSimChip(desc, library);
						TestCircuitHelper.ZeroAllRamChips(sim);
						simAudio = new();
						csim = CompiledSim.Compile(desc, library, useLutCollapse: useLutCollapse, excludeLutNames: excludedLuts);
						csim.UseEventDriven = false;
						csim.ZeroAllRamChips();
						compiledAudio = new();
						t = -1;
						continue;
					}
				}
				string expected = TestCircuitHelper.SnapshotOutputs(sim);
				string actual = SnapshotCompiledOutputs(csim);
				Assert.AreEqual(expected, actual, $"{label} mismatch at tick {t} (lut={useLutCollapse})");
			}
		}

		[Test]
		public void CompiledSim_FullStep_MatchesSimChip()
		{
			// 1. MainTest circuits (both uncollapsed and LUT-collapsed)
			string[] combChips = { "ADDER-8", "ALU-8", "DOUBLE DABBLE", "TEST MergeSplit" };
			foreach (bool lut in new[] { false, true })
			{
				foreach (string name in combChips)
				{
					ChipDescription desc = library.GetChipDescription(name);
					System.Random rng = new(42 + name.GetHashCode());
					AssertCompiledMatchesSimChip(name, desc, 60, (t, s, c) =>
					{
						if (t % 3 != 0) return;
						for (int i = 0; i < desc.InputPins.Length; i++)
						{
							int w = desc.InputPins[i].BitCount.BitCount;
							ulong mask = w >= 32 ? uint.MaxValue : (1UL << w) - 1UL;
							ulong val = (ulong)rng.Next() & mask;
							TestCircuitHelper.SetPinValue(s.InputPins[i], val);
							c.SetRootInput(i, (uint)val);
						}
					}, useLutCollapse: lut);
				}

				AssertCompiledMatchesSimChip("RAM-sync", library.GetChipDescription("RAM-sync"), 120, (t, s, c) =>
				{
					ulong store = (ulong)((t / 4) & 1);
					ulong clk = (ulong)(t & 1);
					ulong addr = (ulong)((t / 8) % 16);
					ulong data = (ulong)((t * 37 + 11) & 0xFF);
					TestCircuitHelper.SetPinValue(s.InputPins[0], store); c.SetRootInput(0, (uint)store);
					TestCircuitHelper.SetPinValue(s.InputPins[1], clk);   c.SetRootInput(1, (uint)clk);
					TestCircuitHelper.SetPinValue(s.InputPins[2], addr);  c.SetRootInput(2, (uint)addr);
					TestCircuitHelper.SetPinValue(s.InputPins[3], data);  c.SetRootInput(3, (uint)data);
				}, useLutCollapse: lut);

				AssertCompiledMatchesSimChip("RAM-256×8 (async)", library.GetChipDescription("RAM-256×8 (async)"), 80, (t, s, c) =>
				{
					ulong store = (ulong)((t % 3 == 0) ? 1 : 0);
					ulong addr = (ulong)((t / 2) % 16);
					ulong data = (ulong)((t * 53 + 7) & 0xFF);
					TestCircuitHelper.SetPinValue(s.InputPins[0], store); c.SetRootInput(0, (uint)store);
					TestCircuitHelper.SetPinValue(s.InputPins[1], addr);  c.SetRootInput(1, (uint)addr);
					TestCircuitHelper.SetPinValue(s.InputPins[2], data);  c.SetRootInput(2, (uint)data);
				}, useLutCollapse: lut);

				AssertCompiledMatchesSimChip("WIP2", library.GetChipDescription("WIP2"), 40, (t, s, c) =>
				{
					ulong v = (ulong)((t / 4) & 1);
					TestCircuitHelper.SetPinValue(s.InputPins[0], v); c.SetRootInput(0, (uint)v);
				}, useLutCollapse: lut);
			}

			// 2. Cold-cache LUT collapsing works directly inside CompiledSim.Compile
			SimChip.ClearCombinationalCaches();
			var coldSubs = Enumerable.Range(0, 20).Select(i => TestCircuitHelper.Sub("ADDER-4", i + 1)).ToArray();
			var adder4 = library.GetChipDescription("ADDER-4");
			var coldTop = TestCircuitHelper.MakeCustomChip("T_COLD_LUT",
				new[] { TestCircuitHelper.Pin("A", 100, 4), TestCircuitHelper.Pin("B", 101, 4), TestCircuitHelper.Pin("C", 102, 1) },
				new[] { TestCircuitHelper.Pin("O", 200, 4), TestCircuitHelper.Pin("CO", 201, 1) },
				coldSubs,
				new[]
				{
					TestCircuitHelper.Wire(100, 0, 1, adder4.InputPins[0].ID),
					TestCircuitHelper.Wire(101, 0, 1, adder4.InputPins[1].ID),
					TestCircuitHelper.Wire(102, 0, 1, adder4.InputPins[2].ID),
					TestCircuitHelper.Wire(1, adder4.OutputPins[1].ID, 200, 0),
					TestCircuitHelper.Wire(1, adder4.OutputPins[0].ID, 201, 0),
				});
			CompiledSim coldCompiled = CompiledSim.Compile(coldTop, library, useLutCollapse: true);
			Assert.AreEqual(1, coldCompiled.Luts.Length, "Cold-cache CompiledSim.Compile must build and collapse ADDER-4 LUT");
			Assert.AreEqual(20, coldCompiled.ChipCount, "All 20 ADDER-4 instances must compile to single Lut ops");

			// 3. Individual builtin chip semantics
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);
			string triName = ChipTypeHelper.GetName(ChipType.TriStateBuffer);
			string detName = ChipTypeHelper.GetName(ChipType.Detector);
			string pulseName = ChipTypeHelper.GetName(ChipType.Pulse);
			string clkName = ChipTypeHelper.GetName(ChipType.Clock);
			string constName = ChipTypeHelper.GetName(ChipType.Constant_8Bit);
			string romName = ChipTypeHelper.GetName(ChipType.Rom_256x16);
			string ramName = ChipTypeHelper.GetName(ChipType.dev_Ram_8Bit);
			string eepromName = ChipTypeHelper.GetName(ChipType.EEPROM_256x16);
			string toggleName = ChipTypeHelper.GetName(ChipType.Toggle);
			string buttonName = ChipTypeHelper.GetName(ChipType.Button);
			string dotName = ChipTypeHelper.GetName(ChipType.DisplayDot);
			string rgbName = ChipTypeHelper.GetName(ChipType.DisplayRGB);
			string rgb8Name = ChipTypeHelper.GetName(ChipType.DisplayRGB8BitColor);
			string touchName = ChipTypeHelper.GetName(ChipType.DisplayRGBTouch);
			string touch8Name = ChipTypeHelper.GetName(ChipType.DisplayRGBTouch8BitColor);

			var triDesc = library.GetChipDescription(triName);
			AssertCompiledMatchesSimChip("TriStateBuffer", TestCircuitHelper.MakeCustomChip("C_TRI",
				new[] { TestCircuitHelper.Pin("D", 1, 1), TestCircuitHelper.Pin("E", 2, 1) },
				new[] { TestCircuitHelper.Pin("O", 3, 1) },
				new[] { TestCircuitHelper.Sub(triName, 10) },
				new[] { TestCircuitHelper.Wire(1, 0, 10, triDesc.InputPins[0].ID), TestCircuitHelper.Wire(2, 0, 10, triDesc.InputPins[1].ID), TestCircuitHelper.Wire(10, triDesc.OutputPins[0].ID, 3, 0) }),
				24, (t, s, c) =>
				{
					uint d = (uint)(t & 1), e = (uint)((t >> 1) & 1), tri = (uint)((t >> 2) & 1);
					TestCircuitHelper.SetPinValue(s.InputPins[0], d & ~tri, tri); c.SetRootInput(0, d & ~tri, tri);
					TestCircuitHelper.SetPinValue(s.InputPins[1], e); c.SetRootInput(1, e);
				});

			var detDesc = library.GetChipDescription(detName);
			AssertCompiledMatchesSimChip("Detector", TestCircuitHelper.MakeCustomChip("C_DET",
				new[] { TestCircuitHelper.Pin("I", 1, 1) },
				new[] { TestCircuitHelper.Pin("L", 2, 1), TestCircuitHelper.Pin("H", 3, 1), TestCircuitHelper.Pin("Z", 4, 1) },
				new[] { TestCircuitHelper.Sub(detName, 10) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, detDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(10, detDesc.OutputPins[0].ID, 2, 0),
					TestCircuitHelper.Wire(10, detDesc.OutputPins[1].ID, 3, 0),
					TestCircuitHelper.Wire(10, detDesc.OutputPins[2].ID, 4, 0),
				}),
				18, (t, s, c) =>
				{
					int mode = t % 3;
					uint val = mode == 1 ? 1u : 0u, tri = mode == 2 ? 1u : 0u;
					TestCircuitHelper.SetPinValue(s.InputPins[0], val, tri); c.SetRootInput(0, val, tri);
				});

			var pulseDesc = library.GetChipDescription(pulseName);
			AssertCompiledMatchesSimChip("Pulse", TestCircuitHelper.MakeCustomChip("C_PULSE",
				new[] { TestCircuitHelper.Pin("I", 1, 1) },
				new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(pulseName, 10, new uint[] { 5, 0, 0 }) },
				new[] { TestCircuitHelper.Wire(1, 0, 10, pulseDesc.InputPins[0].ID), TestCircuitHelper.Wire(10, pulseDesc.OutputPins[0].ID, 2, 0) }),
				40, (t, s, c) =>
				{
					uint v = (uint)((t == 2 || t == 3 || t == 20) ? 1 : 0);
					uint tri = (uint)(t >= 30 ? 1 : 0);
					TestCircuitHelper.SetPinValue(s.InputPins[0], v & ~tri, tri); c.SetRootInput(0, v & ~tri, tri);
				});

			var clkDesc = library.GetChipDescription(clkName);
			AssertCompiledMatchesSimChip("Clock", TestCircuitHelper.MakeCustomChip("C_CLK",
				null, new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(clkName, 10) },
				new[] { TestCircuitHelper.Wire(10, clkDesc.OutputPins[0].ID, 2, 0) }),
				30, null, stepsPerClock: 3);

			var constDesc = library.GetChipDescription(constName);
			AssertCompiledMatchesSimChip("Constant_8Bit", TestCircuitHelper.MakeCustomChip("C_CONST",
				null, new[] { TestCircuitHelper.Pin("O", 2, 8) },
				new[] { TestCircuitHelper.Sub(constName, 10, new uint[] { 0x5A }) },
				new[] { TestCircuitHelper.Wire(10, constDesc.OutputPins[0].ID, 2, 0) }), 5, null);

			uint[] romInit = new uint[256];
			for (int i = 0; i < 256; i++) romInit[i] = (uint)(((i * 17) & 0xFF) << 8 | ((255 - i) & 0xFF));
			var romDesc = library.GetChipDescription(romName);
			AssertCompiledMatchesSimChip("Rom_256x16", TestCircuitHelper.MakeCustomChip("C_ROM",
				new[] { TestCircuitHelper.Pin("A", 1, 8) },
				new[] { TestCircuitHelper.Pin("HI", 2, 8), TestCircuitHelper.Pin("LO", 3, 8) },
				new[] { TestCircuitHelper.Sub(romName, 10, romInit) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, romDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(10, romDesc.OutputPins[0].ID, 2, 0),
					TestCircuitHelper.Wire(10, romDesc.OutputPins[1].ID, 3, 0),
				}),
				40, (t, s, c) => { uint a = (uint)((t * 13) & 0xFF); TestCircuitHelper.SetPinValue(s.InputPins[0], a); c.SetRootInput(0, a); });

			var ramDesc = library.GetChipDescription(ramName);
			AssertCompiledMatchesSimChip("dev_Ram_8Bit", TestCircuitHelper.MakeCustomChip("C_RAM",
				new[] { TestCircuitHelper.Pin("A", 1, 8), TestCircuitHelper.Pin("D", 2, 8), TestCircuitHelper.Pin("W", 3, 1), TestCircuitHelper.Pin("R", 4, 1), TestCircuitHelper.Pin("C", 5, 1) },
				new[] { TestCircuitHelper.Pin("O", 6, 8) },
				new[] { TestCircuitHelper.Sub(ramName, 10) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, ramDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(2, 0, 10, ramDesc.InputPins[1].ID),
					TestCircuitHelper.Wire(3, 0, 10, ramDesc.InputPins[2].ID),
					TestCircuitHelper.Wire(4, 0, 10, ramDesc.InputPins[3].ID),
					TestCircuitHelper.Wire(5, 0, 10, ramDesc.InputPins[4].ID),
					TestCircuitHelper.Wire(10, ramDesc.OutputPins[0].ID, 6, 0),
				}),
				60, (t, s, c) =>
				{
					uint a = (uint)((t / 2) % 8), d = (uint)((t * 29) & 0xFF), w = (uint)(t < 20 ? 1 : 0), r = (uint)(t == 45 ? 1 : 0), clk = (uint)(t & 1);
					TestCircuitHelper.SetPinValue(s.InputPins[0], a); c.SetRootInput(0, a);
					TestCircuitHelper.SetPinValue(s.InputPins[1], d); c.SetRootInput(1, d);
					TestCircuitHelper.SetPinValue(s.InputPins[2], w); c.SetRootInput(2, w);
					TestCircuitHelper.SetPinValue(s.InputPins[3], r); c.SetRootInput(3, r);
					TestCircuitHelper.SetPinValue(s.InputPins[4], clk); c.SetRootInput(4, clk);
				});

			var eepDesc = library.GetChipDescription(eepromName);
			AssertCompiledMatchesSimChip("EEPROM_256x16", TestCircuitHelper.MakeCustomChip("C_EEP",
				new[] { TestCircuitHelper.Pin("A", 1, 8), TestCircuitHelper.Pin("DHI", 2, 8), TestCircuitHelper.Pin("DLO", 3, 8), TestCircuitHelper.Pin("W", 4, 1), TestCircuitHelper.Pin("C", 5, 1) },
				new[] { TestCircuitHelper.Pin("HI", 6, 8), TestCircuitHelper.Pin("LO", 7, 8) },
				new[] { TestCircuitHelper.Sub(eepromName, 10, new uint[257]) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, eepDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(2, 0, 10, eepDesc.InputPins[1].ID),
					TestCircuitHelper.Wire(3, 0, 10, eepDesc.InputPins[2].ID),
					TestCircuitHelper.Wire(4, 0, 10, eepDesc.InputPins[3].ID),
					TestCircuitHelper.Wire(5, 0, 10, eepDesc.InputPins[4].ID),
					TestCircuitHelper.Wire(10, eepDesc.OutputPins[0].ID, 6, 0),
					TestCircuitHelper.Wire(10, eepDesc.OutputPins[1].ID, 7, 0),
				}),
				40, (t, s, c) =>
				{
					uint a = (uint)((t / 2) % 8), hi = (uint)((t * 11) & 0xFF), lo = (uint)((t * 23) & 0xFF), w = (uint)(t < 20 ? 1 : 0), clk = (uint)(t & 1);
					TestCircuitHelper.SetPinValue(s.InputPins[0], a); c.SetRootInput(0, a);
					TestCircuitHelper.SetPinValue(s.InputPins[1], hi); c.SetRootInput(1, hi);
					TestCircuitHelper.SetPinValue(s.InputPins[2], lo); c.SetRootInput(2, lo);
					TestCircuitHelper.SetPinValue(s.InputPins[3], w); c.SetRootInput(3, w);
					TestCircuitHelper.SetPinValue(s.InputPins[4], clk); c.SetRootInput(4, clk);
				});

			AssertCompiledMatchesSimChip("Toggle", TestCircuitHelper.MakeCustomChip("C_TOG",
				null, new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(toggleName, 10, new uint[] { 1 }) },
				new[] { TestCircuitHelper.Wire(10, library.GetChipDescription(toggleName).OutputPins[0].ID, 2, 0) }), 5, null);

			AssertCompiledMatchesSimChip("Button", TestCircuitHelper.MakeCustomChip("C_BTN",
				null, new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(buttonName, 10, new uint[] { 0 }) },
				new[] { TestCircuitHelper.Wire(10, library.GetChipDescription(buttonName).OutputPins[0].ID, 2, 0) }), 5, null);

			foreach (string dispName in new[] { rgbName, rgb8Name, touchName, touch8Name })
			{
				var dd = library.GetChipDescription(dispName);
				var outs = dd.OutputPins.Select((p, i) => TestCircuitHelper.Pin($"O{i}", 20 + i, p.BitCount.BitCount)).ToArray();
				var ins = dd.InputPins.Select((p, i) => TestCircuitHelper.Pin($"I{i}", 1 + i, p.BitCount.BitCount)).ToArray();
				var wires = dd.InputPins.Select((p, i) => TestCircuitHelper.Wire(1 + i, 0, 10, p.ID))
					.Concat(dd.OutputPins.Select((p, i) => TestCircuitHelper.Wire(10, p.ID, 20 + i, 0))).ToArray();
				AssertCompiledMatchesSimChip(dispName, TestCircuitHelper.MakeCustomChip($"C_{dispName}", ins, outs,
					new[] { TestCircuitHelper.Sub(dispName, 10) }, wires),
					36, (t, s, c) =>
					{
						uint addr = (uint)((t / 2) % 4);
						uint r = (uint)((t * 3) & 0xF);
						uint g = (uint)((t * 5) & 0xF);
						uint b = (uint)((t * 7) & 0xF);
						uint rst = (uint)(t == 28 ? 1 : 0);
						uint wrt = (uint)(t < 16 ? 1 : 0);
						uint refP = (uint)(t % 4 == 2 ? 1 : 0);
						uint clk = (uint)(t & 1);
						uint[] vals = { addr, r, g, b, rst, wrt, refP, clk };
						for (int i = 0; i < vals.Length; i++) { TestCircuitHelper.SetPinValue(s.InputPins[i], vals[i]); c.SetRootInput(i, vals[i]); }
					});
			}

			var dotDesc = library.GetChipDescription(dotName);
			AssertCompiledMatchesSimChip("DisplayDot", TestCircuitHelper.MakeCustomChip("C_DOT",
				dotDesc.InputPins.Select((p, i) => TestCircuitHelper.Pin($"I{i}", 1 + i, p.BitCount.BitCount)).ToArray(),
				new[] { TestCircuitHelper.Pin("O", 20, 1) },
				new[] { TestCircuitHelper.Sub(dotName, 10) },
				dotDesc.InputPins.Select((p, i) => TestCircuitHelper.Wire(1 + i, 0, 10, p.ID))
					.Concat(new[] { TestCircuitHelper.Wire(10, dotDesc.OutputPins[0].ID, 20, 0) }).ToArray()),
				32, (t, s, c) =>
				{
					uint[] vals = { (uint)((t / 2) % 4), (uint)(t & 1), (uint)(t == 24 ? 1 : 0), (uint)(t < 14 ? 1 : 0), (uint)(t % 4 == 2 ? 1 : 0), (uint)(t & 1) };
					for (int i = 0; i < vals.Length; i++) { TestCircuitHelper.SetPinValue(s.InputPins[i], vals[i]); c.SetRootInput(i, vals[i]); }
				});

			// 4. Wide Merge/Split/Bus/Conflict (1..512 bits including non-64-aligned 65, 72, 96, 144)
			(int total, int part)[] wideCases = { (1, 1), (8, 1), (32, 8), (64, 8), (65, 1), (72, 8), (72, 24), (96, 32), (128, 64), (144, 72), (256, 64), (512, 64) };
			foreach (var (total, part) in wideCases)
			{
				string mName = $"CT_M_{total}_{part}";
				string sName = $"CT_S_{total}_{part}";
				string bName = $"CT_B_{total}";
				library.NotifyChipSaved(TestCircuitHelper.CreateCustomMergeChip(mName, part, total));
				library.NotifyChipSaved(TestCircuitHelper.CreateCustomSplitChip(sName, total, part));
				library.NotifyChipSaved(TestCircuitHelper.CreateCustomBusChip(bName, total));
				int numParts = total / part;
				var ins = Enumerable.Range(0, numParts).Select(i => TestCircuitHelper.Pin($"I{i}", 100 + i, part)).ToArray();
				var outs = Enumerable.Range(0, numParts).Select(i => TestCircuitHelper.Pin($"O{i}", 200 + i, part)).ToArray();
				var wires = new List<WireDescription>();
				for (int i = 0; i < numParts; i++)
				{
					wires.Add(TestCircuitHelper.Wire(100 + i, 0, 1, i));
					wires.Add(TestCircuitHelper.Wire(3, i + 1, 200 + i, 0));
				}
				wires.Add(TestCircuitHelper.Wire(1, numParts, 2, 0));
				wires.Add(TestCircuitHelper.Wire(2, 1, 3, 0));
				var top = TestCircuitHelper.MakeCustomChip($"CT_TOP_{total}_{part}", ins, outs,
					new[] { TestCircuitHelper.Sub(mName, 1), TestCircuitHelper.Sub(bName, 2), TestCircuitHelper.Sub(sName, 3) }, wires.ToArray());
				AssertCompiledMatchesSimChip($"Wide_{total}_{part}", top, 6, (t, s, c) =>
				{
					for (int i = 0; i < numParts; i++)
					{
						if (part <= 32)
						{
							ulong mask = part == 32 ? uint.MaxValue : (1UL << part) - 1UL;
							ulong tri = ((i + t) % 4 == 0) ? (1UL << (part > 1 ? 1 : 0)) & mask : 0UL;
							ulong val = (0xA55AC33CUL ^ (ulong)(i * 37 + t * 13)) & mask & ~tri;
							TestCircuitHelper.SetPinValue(s.InputPins[i], val, tri);
							c.SetRootInput(i, (uint)val, (uint)tri);
						}
						else
						{
							int words = PinStateValue.WordCount(part);
							ulong[] vals = new ulong[words], tris = new ulong[words];
							for (int wd = 0; wd < words; wd++)
							{
								ulong remMask = (wd == words - 1 && (part & 63) != 0) ? (1UL << (part & 63)) - 1UL : ulong.MaxValue;
								tris[wd] = ((wd == 0 ? 0x2UL : 0x4UL) << ((i + t) & 3)) & remMask;
								vals[wd] = (0xF0E1D2C3B4A59687UL ^ (ulong)(i * 131 + wd * 17 + t * 29)) & remMask & ~tris[wd];
							}
							TestCircuitHelper.SetPinWide(ref s.InputPins[i].State, vals, tris);
							c.SetRootInputWide(i, vals, tris);
						}
					}
				});
			}

			// 5. System.Random acyclic NAND DAGs (50 circuits)
			System.Random dagRng = new(12345);
			for (int g = 0; g < 12; g++)
			{
				int nIn = 4, nGates = 24, nOut = 4;
				var ins = Enumerable.Range(0, nIn).Select(i => TestCircuitHelper.Pin($"I{i}", 1 + i, 1)).ToArray();
				var outs = Enumerable.Range(0, nOut).Select(i => TestCircuitHelper.Pin($"O{i}", 100 + i, 1)).ToArray();
				var subs = Enumerable.Range(0, nGates).Select(i => TestCircuitHelper.Sub(nandName, 1000 + i)).ToArray();
				var wires = new List<WireDescription>();
				for (int i = 0; i < nGates; i++)
				{
					int pool = nIn + i;
					for (int k = 0; k < 2; k++)
					{
						int pick = dagRng.Next(pool);
						if (pick < nIn) wires.Add(TestCircuitHelper.Wire(1 + pick, 0, 1000 + i, k));
						else wires.Add(TestCircuitHelper.Wire(1000 + (pick - nIn), 2, 1000 + i, k));
					}
				}
				for (int o = 0; o < nOut; o++)
				{
					int pick = dagRng.Next(nGates);
					wires.Add(TestCircuitHelper.Wire(1000 + pick, 2, 100 + o, 0));
				}
				var dag = TestCircuitHelper.MakeCustomChip($"CT_DAG_{g}", ins, outs, subs, wires.ToArray());
				AssertCompiledMatchesSimChip($"RandomDAG_{g}", dag, 16, (t, s, c) =>
				{
					for (int i = 0; i < nIn; i++)
					{
						uint v = (uint)((t >> i) & 1);
						TestCircuitHelper.SetPinValue(s.InputPins[i], v);
						c.SetRootInput(i, v);
					}
				}, useLutCollapse: false);
			}
		}

		[Test]
		public void CompiledSim_ZeroAllocSteadyState()
		{
			CompiledSim ramSync = CompiledSim.Compile(library.GetChipDescription("RAM-sync"), library, useLutCollapse: true);
			ramSync.UseEventDriven = false;
			ramSync.ZeroAllRamChips();
			SimAudio audio = new();
			for (int i = 0; i < 4; i++) ramSync.Step(audio);

			long allocBefore = GC.GetAllocatedBytesForCurrentThread();
			for (int i = 0; i < 500; i++) ramSync.Step(audio);
			long allocAfter = GC.GetAllocatedBytesForCurrentThread();
			Assert.AreEqual(0L, allocAfter - allocBefore, "CompiledSim steady-state full step must allocate 0 bytes");

			// Also verify wide 256-bit merge/bus/split/conflict compiles and allocates 0 B
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomMergeChip("ZA_M256", 64, 256));
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomBusChip("ZA_B256", 256));
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomSplitChip("ZA_S256", 256, 64));
			var ins = Enumerable.Range(0, 4).Select(i => TestCircuitHelper.Pin($"I{i}", 10 + i, 64)).ToArray();
			var outs = Enumerable.Range(0, 4).Select(i => TestCircuitHelper.Pin($"O{i}", 20 + i, 64)).ToArray();
			var wires = new List<WireDescription>();
			for (int i = 0; i < 4; i++)
			{
				wires.Add(TestCircuitHelper.Wire(10 + i, 0, 1, i));
				wires.Add(TestCircuitHelper.Wire(3, i + 1, 20 + i, 0));
			}
			wires.Add(TestCircuitHelper.Wire(1, 4, 2, 0));
			wires.Add(TestCircuitHelper.Wire(1, 4, 2, 0));
			wires.Add(TestCircuitHelper.Wire(2, 1, 3, 0));
			CompiledSim wide = CompiledSim.Compile(TestCircuitHelper.MakeCustomChip("ZA_WIDE256", ins, outs, new[]
			{
				TestCircuitHelper.Sub("ZA_M256", 1),
				TestCircuitHelper.Sub("ZA_B256", 2),
				TestCircuitHelper.Sub("ZA_S256", 3),
			}, wires.ToArray()), library, useLutCollapse: false);
			wide.UseEventDriven = false;
			for (int i = 0; i < 4; i++) wide.Step(audio);
			allocBefore = GC.GetAllocatedBytesForCurrentThread();
			for (int i = 0; i < 1000; i++) wide.Step(audio);
			allocAfter = GC.GetAllocatedBytesForCurrentThread();
			Assert.AreEqual(0L, allocAfter - allocBefore, "CompiledSim 256-bit steady-state must allocate 0 bytes");
		}

		void AssertEventDrivenMatchesFullStep(string label, ChipDescription desc, int ticks, Action<int, CompiledSim, CompiledSim> setInputs, bool useLutCollapse = false, int stepsPerClock = 1, bool checkDeterministic = true, bool checkAudio = false)
		{
			Simulator.Reset();
			Simulator.stepsPerClockTransition = stepsPerClock;
			Simulator.useCaching = true;
			SimChip.ClearCombinationalCaches();

			CompiledSim full = CompiledSim.Compile(desc, library, useLutCollapse: useLutCollapse);
			full.UseEventDriven = false;
			full.ZeroAllRamChips();

			CompiledSim ev = CompiledSim.Compile(desc, library, useLutCollapse: useLutCollapse);
			ev.UseEventDriven = true;
			ev.ZeroAllRamChips();

			SimAudio fullAudio = new();
			SimAudio evAudio = new();

			for (int t = 0; t < ticks; t++)
			{
				setInputs?.Invoke(t, full, ev);
				fullAudio.InitFrame();
				evAudio.InitFrame();
				full.Step(fullAudio);
				ev.Step(evAudio);

				if (checkDeterministic)
				{
					string exp = SnapshotCompiledOutputs(full);
					string act = SnapshotCompiledOutputs(ev);
					Assert.AreEqual(exp, act, $"{label} event-driven mismatch at tick {t}");
				}
				else
				{
					for (int o = 0; o < full.RootOutputWidths.Length; o++)
					{
						int w = full.RootOutputWidths[o];
						if (w <= 32)
						{
							ev.GetRootOutput(o, out _, out uint evTri);
							Assert.AreEqual(0u, evTri, $"{label} conflict output must remain driven at tick {t} out {o}");
						}
						else
						{
							for (int b = 0; b < w; b++)
								Assert.AreNotEqual(PinStateValue.LOGIC_DISCONNECTED, ev.GetRootOutputTristatedBit(o, b), $"{label} wide conflict output bit {b} must remain driven at tick {t}");
						}
					}
				}

				if (checkAudio)
				{
					fullAudio.NotifyAllNotesRegistered(1.0);
					evAudio.NotifyAllNotesRegistered(1.0);
					for (int i = 0; i < SimAudio.freqCount; i++)
						Assert.AreEqual(fullAudio.targetAmplitudesPerFreq[i], evAudio.targetAmplitudesPerFreq[i], $"{label} audio freq {i} mismatch at tick {t}");
				}
			}
		}

		[Test]
		public void CompiledSim_EventDriven_MatchesFullStep_Fuzz500()
		{
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);
			string pulseName = ChipTypeHelper.GetName(ChipType.Pulse);
			string clkName = ChipTypeHelper.GetName(ChipType.Clock);
			string buzName = ChipTypeHelper.GetName(ChipType.Buzzer);
			string btnName = ChipTypeHelper.GetName(ChipType.Button);
			string togName = ChipTypeHelper.GetName(ChipType.Toggle);
			string rgbName = ChipTypeHelper.GetName(ChipType.DisplayRGB);
			string eepName = ChipTypeHelper.GetName(ChipType.EEPROM_256x16);

			// 1. 1-gate NAND feedback oscillator (N0.in0 = N0.out, N0.in1 = EN)
			var nand1 = TestCircuitHelper.MakeCustomChip("EV_NAND_FB",
				new[] { TestCircuitHelper.Pin("EN", 1, 1) },
				new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 10) },
				new[]
				{
					TestCircuitHelper.Wire(10, 2, 10, 0),
					TestCircuitHelper.Wire(1, 0, 10, 1),
					TestCircuitHelper.Wire(10, 2, 2, 0),
				});
			AssertEventDrivenMatchesFullStep("1-gate NAND feedback", nand1, 500, (t, f, e) =>
			{
				uint en = (uint)(t < 200 || t >= 300 ? 1 : 0);
				f.SetRootInput(0, en); e.SetRootInput(0, en);
			});

			// 2. 3-gate NOT ring oscillator (using NANDs with tied inputs)
			var ring3 = TestCircuitHelper.MakeCustomChip("EV_RING3",
				null,
				new[] { TestCircuitHelper.Pin("O0", 1, 1), TestCircuitHelper.Pin("O1", 2, 1), TestCircuitHelper.Pin("O2", 3, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 10), TestCircuitHelper.Sub(nandName, 11), TestCircuitHelper.Sub(nandName, 12) },
				new[]
				{
					TestCircuitHelper.Wire(12, 2, 10, 0), TestCircuitHelper.Wire(12, 2, 10, 1),
					TestCircuitHelper.Wire(10, 2, 11, 0), TestCircuitHelper.Wire(10, 2, 11, 1),
					TestCircuitHelper.Wire(11, 2, 12, 0), TestCircuitHelper.Wire(11, 2, 12, 1),
					TestCircuitHelper.Wire(10, 2, 1, 0), TestCircuitHelper.Wire(11, 2, 2, 0), TestCircuitHelper.Wire(12, 2, 3, 0),
				});
			AssertEventDrivenMatchesFullStep("3-gate ring osc", ring3, 500, null);

			// 3. SR Latch (active-low NAND pair: set, hold, reset, hold)
			var srLatch = TestCircuitHelper.MakeCustomChip("EV_SR",
				new[] { TestCircuitHelper.Pin("SB", 1, 1), TestCircuitHelper.Pin("RB", 2, 1) },
				new[] { TestCircuitHelper.Pin("Q", 3, 1), TestCircuitHelper.Pin("QB", 4, 1) },
				new[] { TestCircuitHelper.Sub(nandName, 10), TestCircuitHelper.Sub(nandName, 11) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, 0),
					TestCircuitHelper.Wire(11, 2, 10, 1),
					TestCircuitHelper.Wire(10, 2, 11, 0),
					TestCircuitHelper.Wire(2, 0, 11, 1),
					TestCircuitHelper.Wire(10, 2, 3, 0),
					TestCircuitHelper.Wire(11, 2, 4, 0),
				});
			AssertEventDrivenMatchesFullStep("SR latch", srLatch, 500, (t, f, e) =>
			{
				int phase = (t / 25) % 4;
				uint sb = phase == 0 ? 0u : 1u;
				uint rb = phase == 2 ? 0u : 1u;
				f.SetRootInput(0, sb); e.SetRootInput(0, sb);
				f.SetRootInput(1, rb); e.SetRootInput(1, rb);
			});

			// 4. RAM-sync & RAM-256x8 (async) uncollapsed over 500 ticks
			AssertEventDrivenMatchesFullStep("RAM-sync", library.GetChipDescription("RAM-sync"), 500, (t, f, e) =>
			{
				uint store = (uint)((t / 10) & 1);
				uint clk = (uint)(t & 1);
				uint addr = (uint)((t / 20) % 16);
				uint data = (uint)((t * 37 + 11) & 0xFF);
				f.SetRootInput(0, store); e.SetRootInput(0, store);
				f.SetRootInput(1, clk);   e.SetRootInput(1, clk);
				f.SetRootInput(2, addr);  e.SetRootInput(2, addr);
				f.SetRootInput(3, data);  e.SetRootInput(3, data);
			});

			AssertEventDrivenMatchesFullStep("RAM-256x8 (async)", library.GetChipDescription("RAM-256×8 (async)"), 500, (t, f, e) =>
			{
				uint store = (uint)(t % 5 == 0 ? 1 : 0);
				uint addr = (uint)((t / 3) % 16);
				uint data = (uint)((t * 53 + 7) & 0xFF);
				f.SetRootInput(0, store); e.SetRootInput(0, store);
				f.SetRootInput(1, addr);  e.SetRootInput(1, addr);
				f.SetRootInput(2, data);  e.SetRootInput(2, data);
			});

			// 5. Pulse durations 1, 5, 50
			var pulseDesc = library.GetChipDescription(pulseName);
			foreach (uint dur in new uint[] { 1, 5, 50 })
			{
				var pulseTop = TestCircuitHelper.MakeCustomChip($"EV_PULSE_{dur}",
					new[] { TestCircuitHelper.Pin("I", 1, 1) },
					new[] { TestCircuitHelper.Pin("O", 2, 1) },
					new[] { TestCircuitHelper.Sub(pulseName, 10, new uint[] { dur, 0, 0 }) },
					new[] { TestCircuitHelper.Wire(1, 0, 10, pulseDesc.InputPins[0].ID), TestCircuitHelper.Wire(10, pulseDesc.OutputPins[0].ID, 2, 0) });
				AssertEventDrivenMatchesFullStep($"Pulse dur={dur}", pulseTop, 500, (t, f, e) =>
				{
					uint v = (uint)((t == 5 || t == 6 || t == 120 || t == 300 || (t >= 350 && t < 420)) ? 1 : 0);
					uint tri = (uint)(t >= 450 && t < 470 ? 1 : 0);
					f.SetRootInput(0, v & ~tri, tri);
					e.SetRootInput(0, v & ~tri, tri);
				});
			}

			// 6. Clock stepsPerClockTransition 1, 10, 250
			var clkDesc = library.GetChipDescription(clkName);
			var clkTop = TestCircuitHelper.MakeCustomChip("EV_CLK", null,
				new[] { TestCircuitHelper.Pin("O", 2, 1) },
				new[] { TestCircuitHelper.Sub(clkName, 10) },
				new[] { TestCircuitHelper.Wire(10, clkDesc.OutputPins[0].ID, 2, 0) });
			foreach (int spc in new[] { 1, 10, 250 })
			{
				AssertEventDrivenMatchesFullStep($"Clock spc={spc}", clkTop, 500, null, stepsPerClock: spc);
			}

			// 7. Buzzer (volume 0 vs non-zero)
			var buzDesc = library.GetChipDescription(buzName);
			var buzTop = TestCircuitHelper.MakeCustomChip("EV_BUZ",
				new[] { TestCircuitHelper.Pin("F", 1, 8), TestCircuitHelper.Pin("V", 2, 4) },
				Array.Empty<PinDescription>(),
				new[] { TestCircuitHelper.Sub(buzName, 10) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, buzDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(2, 0, 10, buzDesc.InputPins[1].ID),
				});
			AssertEventDrivenMatchesFullStep("Buzzer", buzTop, 500, (t, f, e) =>
			{
				uint freq = (uint)((t / 20) & 0x3F);
				uint vol = (uint)((t / 50) % 2 == 0 ? 0 : 7);
				f.SetRootInput(0, freq); e.SetRootInput(0, freq);
				f.SetRootInput(1, vol);  e.SetRootInput(1, vol);
			}, checkDeterministic: true, checkAudio: true);

			// Verify Buzzer keeps registering while vol > 0 and goes quiet when vol == 0
			{
				CompiledSim buzEv = CompiledSim.Compile(buzTop, library, useLutCollapse: false);
				buzEv.UseEventDriven = true;
				SimAudio audio = new();
				buzEv.SetRootInput(0, 12);
				buzEv.SetRootInput(1, 5);
				for (int t = 0; t < 5; t++) { audio.InitFrame(); buzEv.Step(audio); audio.NotifyAllNotesRegistered(1.0); }
				Assert.Greater(audio.targetAmplitudesPerFreq[12], 0.0, "Active buzzer must register note every tick in event-driven mode");
				buzEv.SetRootInput(1, 0);
				for (int t = 0; t < 3; t++) { audio.InitFrame(); buzEv.Step(audio); audio.NotifyAllNotesRegistered(1.0); }
				Assert.AreEqual(0.0, audio.targetAmplitudesPerFreq[12], "Muted buzzer must stop registering notes");
			}

			// 8. Button & Toggle via SetButtonState / SetToggleState
			var btnDesc = library.GetChipDescription(btnName);
			var togDesc = library.GetChipDescription(togName);
			var uiTop = TestCircuitHelper.MakeCustomChip("EV_UI", null,
				new[] { TestCircuitHelper.Pin("B", 1, 1), TestCircuitHelper.Pin("T", 2, 1) },
				new[] { TestCircuitHelper.Sub(btnName, 10), TestCircuitHelper.Sub(togName, 11, new uint[] { 1 }) },
				new[]
				{
					TestCircuitHelper.Wire(10, btnDesc.OutputPins[0].ID, 1, 0),
					TestCircuitHelper.Wire(11, togDesc.OutputPins[0].ID, 2, 0),
				});
			AssertEventDrivenMatchesFullStep("Button+Toggle", uiTop, 500, (t, f, e) =>
			{
				if (t % 37 == 0)
				{
					bool b = ((t / 37) & 1) == 1;
					f.SetButtonState(f.TopLevelStatefulChipMap[10], b);
					e.SetButtonState(e.TopLevelStatefulChipMap[10], b);
				}
				if (t % 53 == 0)
				{
					bool tg = ((t / 53) & 1) == 0;
					f.SetToggleState(f.TopLevelStatefulChipMap[11], tg);
					e.SetToggleState(e.TopLevelStatefulChipMap[11], tg);
				}
			});

			// 9. DisplayRGB
			var rgbDesc = library.GetChipDescription(rgbName);
			AssertEventDrivenMatchesFullStep("DisplayRGB", TestCircuitHelper.MakeCustomChip("EV_RGB",
				rgbDesc.InputPins.Select((p, i) => TestCircuitHelper.Pin($"I{i}", 1 + i, p.BitCount.BitCount)).ToArray(),
				rgbDesc.OutputPins.Select((p, i) => TestCircuitHelper.Pin($"O{i}", 20 + i, p.BitCount.BitCount)).ToArray(),
				new[] { TestCircuitHelper.Sub(rgbName, 10) },
				rgbDesc.InputPins.Select((p, i) => TestCircuitHelper.Wire(1 + i, 0, 10, p.ID))
					.Concat(rgbDesc.OutputPins.Select((p, i) => TestCircuitHelper.Wire(10, p.ID, 20 + i, 0))).ToArray()),
				500, (t, f, e) =>
				{
					uint[] vals = { (uint)((t / 2) % 16), (uint)((t * 3) & 0xF), (uint)((t * 5) & 0xF), (uint)((t * 7) & 0xF), (uint)(t % 100 == 0 ? 1 : 0), (uint)((t % 3) != 0 ? 1 : 0), (uint)(t % 8 == 4 ? 1 : 0), (uint)(t & 1) };
					for (int i = 0; i < vals.Length; i++) { f.SetRootInput(i, vals[i]); e.SetRootInput(i, vals[i]); }
				});

			// 10. EEPROM 256x16
			var eepDesc = library.GetChipDescription(eepName);
			AssertEventDrivenMatchesFullStep("EEPROM_256x16", TestCircuitHelper.MakeCustomChip("EV_EEP",
				new[] { TestCircuitHelper.Pin("A", 1, 8), TestCircuitHelper.Pin("DHI", 2, 8), TestCircuitHelper.Pin("DLO", 3, 8), TestCircuitHelper.Pin("W", 4, 1), TestCircuitHelper.Pin("C", 5, 1) },
				new[] { TestCircuitHelper.Pin("HI", 6, 8), TestCircuitHelper.Pin("LO", 7, 8) },
				new[] { TestCircuitHelper.Sub(eepName, 10, new uint[257]) },
				new[]
				{
					TestCircuitHelper.Wire(1, 0, 10, eepDesc.InputPins[0].ID),
					TestCircuitHelper.Wire(2, 0, 10, eepDesc.InputPins[1].ID),
					TestCircuitHelper.Wire(3, 0, 10, eepDesc.InputPins[2].ID),
					TestCircuitHelper.Wire(4, 0, 10, eepDesc.InputPins[3].ID),
					TestCircuitHelper.Wire(5, 0, 10, eepDesc.InputPins[4].ID),
					TestCircuitHelper.Wire(10, eepDesc.OutputPins[0].ID, 6, 0),
					TestCircuitHelper.Wire(10, eepDesc.OutputPins[1].ID, 7, 0),
				}),
				500, (t, f, e) =>
				{
					uint a = (uint)((t / 2) % 32), hi = (uint)((t * 11) & 0xFF), lo = (uint)((t * 23) & 0xFF), w = (uint)(t < 200 ? 1 : 0), clk = (uint)(t & 1);
					f.SetRootInput(0, a); e.SetRootInput(0, a);
					f.SetRootInput(1, hi); e.SetRootInput(1, hi);
					f.SetRootInput(2, lo); e.SetRootInput(2, lo);
					f.SetRootInput(3, w); e.SetRootInput(3, w);
					f.SetRootInput(4, clk); e.SetRootInput(4, clk);
				});

			// 11. 3-driver conflict (Z + 0 + 1) on 1-bit and 128-bit pins
			var conf3 = TestCircuitHelper.MakeCustomChip("EV_CONF3",
				new[] { TestCircuitHelper.Pin("A", 1, 1), TestCircuitHelper.Pin("B", 2, 1), TestCircuitHelper.Pin("C", 3, 1) },
				new[] { TestCircuitHelper.Pin("O", 4, 1) },
				Array.Empty<SubChipDescription>(),
				new[] { TestCircuitHelper.Wire(1, 0, 4, 0), TestCircuitHelper.Wire(2, 0, 4, 0), TestCircuitHelper.Wire(3, 0, 4, 0) });
			AssertEventDrivenMatchesFullStep("3-driver conflict 1-bit", conf3, 500, (t, f, e) =>
			{
				// Z + 0 + 1 triggers conflict on non-first drivers
				uint a = 0, aT = 1, b = 0, bT = 0, c = 1, cT = 0;
				if (t >= 200 && t < 350) { a = 1; aT = 0; b = 1; bT = 0; c = 1; cT = 0; }
				f.SetRootInput(0, a, aT); e.SetRootInput(0, a, aT);
				f.SetRootInput(1, b, bT); e.SetRootInput(1, b, bT);
				f.SetRootInput(2, c, cT); e.SetRootInput(2, c, cT);
			}, checkDeterministic: false);

			var conf3Wide = TestCircuitHelper.MakeCustomChip("EV_CONF3_128",
				new[] { TestCircuitHelper.Pin("A", 1, 128), TestCircuitHelper.Pin("B", 2, 128), TestCircuitHelper.Pin("C", 3, 128) },
				new[] { TestCircuitHelper.Pin("O", 4, 128) },
				Array.Empty<SubChipDescription>(),
				new[] { TestCircuitHelper.Wire(1, 0, 4, 0), TestCircuitHelper.Wire(2, 0, 4, 0), TestCircuitHelper.Wire(3, 0, 4, 0) });
			ulong[] wZero = { 0UL, 0UL };
			ulong[] wAll = { ulong.MaxValue, ulong.MaxValue };
			ulong[] wBit65 = { 0UL, 2UL };
			AssertEventDrivenMatchesFullStep("3-driver conflict 128-bit", conf3Wide, 200, (t, f, e) =>
			{
				f.SetRootInputWide(0, wZero, wAll);   e.SetRootInputWide(0, wZero, wAll);
				f.SetRootInputWide(1, wZero, wZero);  e.SetRootInputWide(1, wZero, wZero);
				f.SetRootInputWide(2, wBit65, wZero); e.SetRootInputWide(2, wBit65, wZero);
			}, checkDeterministic: false);
		}

		[Test]
		public void CompiledSim_EventDriven_IdleRam16_FastAndZeroAlloc()
		{
			SubChipDescription[] ram16Subs = Enumerable.Range(0, 16)
				.Select(i => TestCircuitHelper.Sub("RAM-sync", i + 1))
				.ToArray();
			ChipDescription ram16 = TestCircuitHelper.MakeCustomChip("EV_RAM16", null, null, ram16Subs, null);

			CompiledSim sim = CompiledSim.Compile(ram16, library, useLutCollapse: false);
			sim.UseEventDriven = true;
			sim.ZeroAllRamChips();
			SimAudio audio = new();

			// Warmup past init & any tick-2 backward edges
			for (int i = 0; i < 10; i++) sim.Step(audio);

			long allocBefore = GC.GetAllocatedBytesForCurrentThread();
			System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
			const int steps = 10000;
			for (int i = 0; i < steps; i++) sim.Step(audio);
			sw.Stop();
			long allocAfter = GC.GetAllocatedBytesForCurrentThread();

			double usPerStep = sw.Elapsed.TotalMilliseconds * 1000.0 / steps;
			TestContext.WriteLine($"Idle 16x RAM-sync (event-driven, {sim.ChipCount} nodes): {usPerStep:F3} us/step, alloc={allocAfter - allocBefore - 40} B");
			Assert.Less(usPerStep, 5.0, "Idle 16x RAM-sync event-driven step must be < 5 us/step");

			// Measure allocation cleanly without Stopwatch object
			allocBefore = GC.GetAllocatedBytesForCurrentThread();
			for (int i = 0; i < 1000; i++) sim.Step(audio);
			allocAfter = GC.GetAllocatedBytesForCurrentThread();
			Assert.AreEqual(0L, allocAfter - allocBefore, "Idle 16x RAM-sync event-driven step must allocate 0 bytes");
		}
	}
}
