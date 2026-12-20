using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using DLS.Description;
using DLS.Game;
using DLS.Simulation;
using NUnit.Framework;

namespace DLS.Tests.Editor
{
	[TestFixture, Explicit("Benchmark suite — run manually")]
	public class SimulationBenchmarks
	{
		[Test]
		public void RunAllBenchmarks()
		{
			var (projDesc, library) = TestCircuitHelper.LoadMainTestLibrary();
			TestCircuitHelper.InitTestProject(projDesc, library);
			SimAudio audio = new();

			// 1. RAM-sync build + step
			BenchBuildAndStep("RAM-sync", library.GetChipDescription("RAM-sync"), library, 1000, audio);

			// 2. Synthetic 16x RAM-sync (~419k SimChips)
			SubChipDescription[] ram16Subs = Enumerable.Range(0, 16)
				.Select(i => TestCircuitHelper.Sub("RAM-sync", i + 1))
				.ToArray();
			ChipDescription ram16 = TestCircuitHelper.MakeCustomChip("BENCH_RAM16", null, null, ram16Subs, null);
			BenchBuildAndStep("16x RAM-sync", ram16, library, 10, audio);

			// 3. ALU-8 (uncached vs cached)
			ChipDescription aluOrig = library.GetChipDescription("ALU-8");
			string nandName = ChipTypeHelper.GetName(ChipType.Nand);
			_ = nandName;
			Simulator.useCaching = false;
			BenchBuildAndStep("ALU-8 (uncached)", aluOrig, library, 1000, audio);

			ChipDescription aluCached = new()
			{
				Name = "BENCH_ALU8_CACHED",
				ChipType = ChipType.Custom,
				CanBeCached = true,
				ShouldBeCached = true,
				InputPins = aluOrig.InputPins,
				OutputPins = aluOrig.OutputPins,
				SubChips = aluOrig.SubChips,
				Wires = aluOrig.Wires,
				Displays = Array.Empty<DisplayDescription>()
			};
			library.NotifyChipSaved(aluCached);
			ChipDescription aluCachedTop = TestCircuitHelper.MakeCustomChip("BENCH_ALU8_TOP",
				aluOrig.InputPins,
				aluOrig.OutputPins,
				new[] { TestCircuitHelper.Sub("BENCH_ALU8_CACHED", 1) },
				aluOrig.InputPins.Select(p => TestCircuitHelper.Wire(p.ID, 0, 1, p.ID))
					.Concat(aluOrig.OutputPins.Select(p => TestCircuitHelper.Wire(1, p.ID, p.ID, 0)))
					.ToArray());
			Simulator.useCaching = true;
			BenchBuildAndStep("ALU-8 (cached)", aluCachedTop, library, 1000, audio);

			// 4. 256-bit merge -> bus -> split -> conflict (1,000 steps)
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomMergeChip("BM_M256", 64, 256));
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomBusChip("BM_B256", 256));
			library.NotifyChipSaved(TestCircuitHelper.CreateCustomSplitChip("BM_S256", 256, 64));
			var wideIns = Enumerable.Range(0, 4).Select(i => TestCircuitHelper.Pin($"I{i}", 10 + i, 64)).ToArray();
			var wideOuts = Enumerable.Range(0, 4).Select(i => TestCircuitHelper.Pin($"O{i}", 20 + i, 64)).ToArray();
			var wideWires = new List<WireDescription>();
			for (int i = 0; i < 4; i++)
			{
				wideWires.Add(TestCircuitHelper.Wire(10 + i, 0, 1, i));
				wideWires.Add(TestCircuitHelper.Wire(3, i + 1, 20 + i, 0));
			}
			wideWires.Add(TestCircuitHelper.Wire(1, 4, 2, 0));
			wideWires.Add(TestCircuitHelper.Wire(1, 4, 2, 0)); // conflict on bus input
			wideWires.Add(TestCircuitHelper.Wire(2, 1, 3, 0));
			ChipDescription wide256 = TestCircuitHelper.MakeCustomChip("BM_WIDE256", wideIns, wideOuts, new[]
			{
				TestCircuitHelper.Sub("BM_M256", 1),
				TestCircuitHelper.Sub("BM_B256", 2),
				TestCircuitHelper.Sub("BM_S256", 3),
			}, wideWires.ToArray());
			BenchBuildAndStep("256-bit merge/bus/split/conflict", wide256, library, 1000, audio);

			// 5. 18-bit input, 4-output LUT build memory
			var ins18 = Enumerable.Range(0, 18).Select(i => TestCircuitHelper.Pin($"I{i}", 100 + i, 1)).ToArray();
			var outs4 = Enumerable.Range(0, 4).Select(i => TestCircuitHelper.Pin($"O{i}", 200 + i, 1)).ToArray();
			var lut18 = TestCircuitHelper.MakeCustomChip("BM_LUT18", ins18, outs4,
				new[] { TestCircuitHelper.Sub(ChipTypeHelper.GetName(ChipType.Nand), 10) },
				new[]
				{
					TestCircuitHelper.Wire(100, 0, 10, 0),
					TestCircuitHelper.Wire(101, 0, 10, 1),
					TestCircuitHelper.Wire(10, 2, 200, 0),
				}, shouldBeCached: true);
			var lut18Top = TestCircuitHelper.MakeCustomChip("BM_LUT18_TOP", ins18, outs4,
				new[] { TestCircuitHelper.Sub("BM_LUT18", 1) },
				ins18.Select(p => TestCircuitHelper.Wire(p.ID, 0, 1, p.ID))
					.Concat(outs4.Select(p => TestCircuitHelper.Wire(1, p.ID, p.ID, 0)))
					.ToArray());
			library.NotifyChipSaved(lut18);
			SimChip.ClearCombinationalCaches();
			Simulator.useCaching = true;
			SimChip lutSim = Simulator.BuildSimChip(lut18Top, library);
			TestCircuitHelper.StepMany(lutSim, 1, audio); // order pass
			long memBefore = GC.GetTotalMemory(true);
			Stopwatch sw = Stopwatch.StartNew();
			TestCircuitHelper.StepMany(lutSim, 1, audio);
			sw.Stop();
			long memAfter = GC.GetTotalMemory(true);
			TestContext.WriteLine($"[BENCH] 18-bit 4-out LUT build: {sw.Elapsed.TotalMilliseconds:F2} ms, memDelta={(memAfter - memBefore) / (1024.0 * 1024.0):F2} MiB");

			// 6. T11 CompiledSim (SoA full-step) benchmarks
			BenchCompiled("CompiledSim RAM-sync (no LUT)", library.GetChipDescription("RAM-sync"), library, 1000, audio, useLutCollapse: false, eventDriven: false);
			BenchCompiled("CompiledSim RAM-sync (LUT)", library.GetChipDescription("RAM-sync"), library, 1000, audio, useLutCollapse: true, eventDriven: false);
			BenchCompiled("CompiledSim 16x RAM-sync (no LUT)", ram16, library, 50, audio, useLutCollapse: false, eventDriven: false);
			BenchCompiled("CompiledSim 16x RAM-sync (LUT)", ram16, library, 50, audio, useLutCollapse: true, eventDriven: false);

			SubChipDescription[] ram64Subs = Enumerable.Range(0, 64)
				.Select(i => TestCircuitHelper.Sub("RAM-sync", i + 1))
				.ToArray();
			ChipDescription ram64 = TestCircuitHelper.MakeCustomChip("BENCH_RAM64", null, null, ram64Subs, null);
			BenchCompiled("CompiledSim 64x RAM-sync (no LUT)", ram64, library, 10, audio, useLutCollapse: false, eventDriven: false);
			BenchCompiled("CompiledSim 64x RAM-sync (LUT)", ram64, library, 10, audio, useLutCollapse: true, eventDriven: false);

			// 7. T12 Event-driven benchmarks (idle vs active clock)
			BenchCompiled("EventDriven 16x RAM-sync idle (no LUT)", ram16, library, 5000, audio, useLutCollapse: false, eventDriven: true);
			BenchCompiled("EventDriven 16x RAM-sync idle (LUT)", ram16, library, 5000, audio, useLutCollapse: true, eventDriven: true);
			BenchCompiled("EventDriven 64x RAM-sync idle (no LUT)", ram64, library, 5000, audio, useLutCollapse: false, eventDriven: true);
			BenchCompiled("EventDriven 64x RAM-sync idle (LUT)", ram64, library, 5000, audio, useLutCollapse: true, eventDriven: true);

			// Active clock driving a 16x RAM-sync bank (toggles CLK pin every step)
			var ramSyncDesc = library.GetChipDescription("RAM-sync");
			var clkDesc = library.GetChipDescription(ChipTypeHelper.GetName(ChipType.Clock));
			List<SubChipDescription> activeSubs = new() { TestCircuitHelper.Sub(ChipTypeHelper.GetName(ChipType.Clock), 100) };
			List<WireDescription> activeWires = new();
			for (int i = 0; i < 16; i++)
			{
				activeSubs.Add(TestCircuitHelper.Sub("RAM-sync", i + 1));
				activeWires.Add(TestCircuitHelper.Wire(100, clkDesc.OutputPins[0].ID, i + 1, ramSyncDesc.InputPins[1].ID));
			}
			ChipDescription ram16Clk = TestCircuitHelper.MakeCustomChip("BENCH_RAM16_CLK", null, null, activeSubs.ToArray(), activeWires.ToArray());
			Simulator.stepsPerClockTransition = 1;
			BenchCompiled("EventDriven 16x RAM-sync active clk (no LUT)", ram16Clk, library, 50, audio, useLutCollapse: false, eventDriven: true);
			BenchCompiled("EventDriven 16x RAM-sync active clk (LUT)", ram16Clk, library, 50, audio, useLutCollapse: true, eventDriven: true);
		}

		static void BenchBuildAndStep(string label, ChipDescription desc, ChipLibrary library, int steps, SimAudio audio)
		{
			SimChip.ClearCombinationalCaches();
			Simulator.Reset();
			long memBefore = GC.GetTotalMemory(true);
			Stopwatch swBuild = Stopwatch.StartNew();
			SimChip chip = Simulator.BuildSimChip(desc, library);
			swBuild.Stop();
			long memAfter = GC.GetTotalMemory(true);

			// Warmup (includes order pass + any LUT build)
			TestCircuitHelper.StepMany(chip, 2, audio);

			long allocBefore = GC.GetAllocatedBytesForCurrentThread();
			Stopwatch swStep = Stopwatch.StartNew();
			TestCircuitHelper.StepMany(chip, steps, audio);
			swStep.Stop();
			long allocAfter = GC.GetAllocatedBytesForCurrentThread();

			double usPerStep = swStep.Elapsed.TotalMilliseconds * 1000.0 / steps;
			TestContext.WriteLine($"[BENCH] {label}: build={swBuild.Elapsed.TotalMilliseconds:F2} ms, memDelta={(memAfter - memBefore) / (1024.0 * 1024.0):F2} MiB, step={usPerStep:F2} us/step ({steps} steps), alloc={allocAfter - allocBefore} B");
		}

		static void BenchCompiled(string label, ChipDescription desc, ChipLibrary library, int steps, SimAudio audio, bool useLutCollapse, bool eventDriven)
		{
			SimChip.ClearCombinationalCaches();
			Simulator.Reset();
			long memBefore = GC.GetTotalMemory(true);
			Stopwatch swBuild = Stopwatch.StartNew();
			CompiledSim sim = CompiledSim.Compile(desc, library, useLutCollapse: useLutCollapse);
			sim.UseEventDriven = eventDriven;
			swBuild.Stop();
			long memAfter = GC.GetTotalMemory(true);

			// Warmup past init and tick-2 backward edge propagation
			for (int i = 0; i < 6; i++) sim.Step(audio);

			long allocBefore = GC.GetAllocatedBytesForCurrentThread();
			Stopwatch swStep = Stopwatch.StartNew();
			for (int i = 0; i < steps; i++) sim.Step(audio);
			swStep.Stop();
			long allocAfter = GC.GetAllocatedBytesForCurrentThread();

			double usPerStep = swStep.Elapsed.TotalMilliseconds * 1000.0 / steps;
			TestContext.WriteLine($"[BENCH] {label}: nodes={sim.ChipCount}, pins={sim.PinCount}, luts={sim.Luts.Length}, build={swBuild.Elapsed.TotalMilliseconds:F2} ms, memDelta={(memAfter - memBefore) / (1024.0 * 1024.0):F2} MiB, step={usPerStep:F3} us/step ({steps} steps), alloc={allocAfter - allocBefore} B");
		}
	}
}
