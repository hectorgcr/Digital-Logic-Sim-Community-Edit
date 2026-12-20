using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using DLS.Description;
using DLS.Game;
using NUnit.Framework.Interfaces;
using Random = System.Random;
using System.Security.Cryptography;

namespace DLS.Simulation
{
	public static class Constants
	{
		public const uint LOGIC_LOW = 0;
        public const uint LOGIC_HIGH = 1;
        public const uint LOGIC_DISCONNECTED = 2;
    }
    public static class Simulator
	{
		// Used to temporarily pause cache use when a chip is viewed or certain interfaces are open.
		public static bool useCaching = true;
		// Feature flag enabling the flat SoA CompiledSim engine (Project.cs currently keeps SimChip for View mode and live UI editing).
		public static bool useCompiledSim = true;
		public static readonly Random rng = new();
		static readonly Stopwatch stopwatch = Stopwatch.StartNew();
		public static int stepsPerClockTransition;
		public static int simulationFrame;
		static uint pcg_rngState;

		// When sim is first built, or whenever modified, it needs to run a less efficient pass in which the traversal order of the chips is determined
		public static bool needsOrderPass;

		// Every n frames the simulation permits some random modifications to traversal order of sequential chips (to randomize outcome of race conditions)
		public static bool canDynamicReorderThisFrame;

		static SimChip prevRootSimChip;
		static int cachedRtcFrame = -1;
		static uint cachedRtcUnixTime;
		static double elapsedSecondsOld;
		static double deltaTime;
		static SimAudio audioState;

		// Modifications to the sim are made from the main thread, but only applied on the sim thread to avoid conflicts
		static readonly ConcurrentQueue<SimModifyCommand> modificationQueue = new();

		// ---- Simulation outline ----
		// 1) Forward the initial player-controlled input states to all connected pins.
		// 2) Loop over all subchips not yet processed this frame, and process them if they are ready (i.e. all input pins have received all their inputs)
		//    * Note: this means that the input pins must be aware of how many input connections they have (pins choose randomly between conflicting inputs)
		//    * Note: if a pin has zero input connections, it should be considered as always ready
		// 3) Forward the outputs of the processed subchips to their connected pins, and repeat steps 2 & 3 until no more subchips are ready for processing.
		// 4) If all subchips have now been processed, then we're done. This is not necessarily the case though, since if an input pin depends on the output of its parent chip
		//    (directly or indirectly), then it won't receive all its inputs until the chip has already been run, meaning that the chip must be processed before it is ready.
		//    In this case we process one of the remaining unprocessed (and non-ready) subchips at random, and return to step 3.
		//
		// Optimization ideas (todo):
		// * Compute lookup table for combinational chips
		// * Ignore chip if inputs are same as last frame, and no internal pins changed state last frame.
		//   (would have to make exception for chips containing things like clock or key chip, which can activate 'spontaneously')
		// * Create simplified connections network allowing only builtin chips to be processed during simulation

		public static void RunSimulationStep(SimChip rootSimChip, DevPinInstance[] inputPins, SimAudio audioState)
		{
			Simulator.audioState = audioState;
			audioState.InitFrame();

			if (rootSimChip != prevRootSimChip)
			{
				needsOrderPass = true;
				prevRootSimChip = rootSimChip;
			}

			pcg_rngState = (uint)rng.Next();
			canDynamicReorderThisFrame = simulationFrame % 100 == 0;
			simulationFrame++; //

			// Step 1) Get player-controlled input states and copy values to the sim
			for (int i = 0; i < inputPins.Length; i++)
			{
				DevPinInstance input = inputPins[i];
				if (input.Pin.TryGetCachedSimPin(rootSimChip, out SimPin simPin))
				{
					input.Pin.State.CopyFrom(in input.Pin.PlayerInputState);
					simPin.State.CopyFrom(in input.Pin.PlayerInputState);
				}
			}
			
			// Process
			if (needsOrderPass)
			{
				StepChipReorder(rootSimChip);
				needsOrderPass = false;
			}
			else
			{
				StepChip(rootSimChip);
			}

			UpdateAudioState();
			Project.ActiveProject.description.StepsRanSinceCreated++;
		}

		public static void UpdateInPausedState()
		{
			if (audioState != null)
			{
				audioState.InitFrame();
				UpdateAudioState();
			}
		}

		static void UpdateAudioState()
		{
			double elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
			if (simulationFrame <= 1) deltaTime = 0;
			else deltaTime = elapsedSeconds - elapsedSecondsOld;
			elapsedSecondsOld = stopwatch.Elapsed.TotalSeconds;
			audioState.NotifyAllNotesRegistered(deltaTime);
		}

		// Recursively propagate signals through this chip and its subchips
		public static void StepChip(SimChip chip)
		{
			if(SimChip.isCreatingACache)
				chip.ResetReceivedFlagsOnChildrensPins();
			// Propagate signal from all input dev-pins to all their connected pins
			chip.Sim_PropagateInputs();

			// NOTE: subchips are assumed to have been sorted in reverse order of desired visitation
			SimChip[] subChips = chip.SubChips;
			for (int i = subChips.Length - 1; i >= 0; i--)
			{
				SimChip nextSubChip = subChips[i];

				// Every n frames (for performance reasons) the simulation permits some random modifications to the chip traversal order.
				// Here two chips may be swapped if they are not 'ready' (i.e. all inputs have not yet been received for this
				// frame; indicating that the input relies on the output). The purpose of this reordering is to allow some variety in
				// the outcomes of race-conditions (such as an SR latch having both inputs enabled, and then released).
				if (!SimChip.isCreatingACache && canDynamicReorderThisFrame && i > 0 && !nextSubChip.Sim_IsReady() && RandomBool())
				{
					SimChip potentialSwapChip = subChips[i - 1];
					if (!ChipTypeHelper.IsBusOriginType(potentialSwapChip.ChipType))
					{
						nextSubChip = potentialSwapChip;
						(subChips[i], subChips[i - 1]) = (subChips[i - 1], subChips[i]);
					}
				}

				if (nextSubChip.IsBuiltin)
				{
					ProcessBuiltinChip(nextSubChip); // We've reached a built-in chip, so process it directly
				}
				else if (!(useCaching && !nextSubChip.isOnViewPath && nextSubChip.TryProcessingFromCache()))
				{
					if (!nextSubChip.SubChipsBuilt) nextSubChip.EnsureSubChipsBuilt(activeLibrary);
					StepChip(nextSubChip); // Recursively process custom chip
				}

				// Step 3) Forward the outputs of the processed subchip to connected pins
				nextSubChip.Sim_PropagateOutputs();
			}
		}

		// Recursively propagate signals through this chip and its subchips
		// In the process, reorder all subchips based on order in which they become ready for processing (have received all their inputs)
		// Note: the order here is reversed, so those ready first will be at the end of the array
		static void StepChipReorder(SimChip chip)
		{
			chip.Sim_PropagateInputs();

			SimChip[] subChips = chip.SubChips;
			int numRemaining = subChips.Length;

			if (numRemaining > 32)
			{
				StepChipReorderFast(subChips);
				return;
			}

			while (numRemaining > 0)
			{
				int nextSubChipIndex = ChooseNextSubChip(subChips, numRemaining);
				SimChip nextSubChip = subChips[nextSubChipIndex];

				// "Remove" the chosen subchip from remaining sub chips.
				// This is done by moving it to the end of the array and reducing the length of the span by one.
				// This also places the subchip into (reverse) order, so that the traversal order need not be determined again on the next pass.
				(subChips[nextSubChipIndex], subChips[numRemaining - 1]) = (subChips[numRemaining - 1], subChips[nextSubChipIndex]);
				numRemaining--;

				// Process chosen subchip
				if (nextSubChip.ChipType == ChipType.Custom)
				{
					if (!(useCaching && !nextSubChip.isOnViewPath && !nextSubChip.SubChipsBuilt && nextSubChip.TryProcessingFromCache()))
					{
						if (!nextSubChip.SubChipsBuilt) nextSubChip.EnsureSubChipsBuilt(activeLibrary);
						StepChipReorder(nextSubChip);
					}
				}
				else ProcessBuiltinChip(nextSubChip); // We've reached a built-in chip, so process it directly

				// Step 3) Forward the outputs of the processed subchip to connected pins
				nextSubChip.Sim_PropagateOutputs();
			}
		}

		static void StepChipReorderFast(SimChip[] subChips)
		{
			int n = subChips.Length;
			Dictionary<SimChip, int> origIndex = new(n);
			bool[] visited = new bool[n];
			bool[] queued = new bool[n];
			bool[] isBus = new bool[n];
			int[] poolPos = new int[n];
			int[] nonBusPool = new int[n];
			int nonBusCount = 0;
			int[] busPool = new int[n];
			int busCount = 0;
			Queue<int> readyQueue = new();

			for (int i = 0; i < n; i++)
			{
				SimChip sc = subChips[i];
				origIndex[sc] = i;
				bool bus = ChipTypeHelper.IsBusOriginType(sc.ChipType);
				isBus[i] = bus;
				if (bus)
				{
					poolPos[i] = busCount;
					busPool[busCount++] = i;
				}
				else
				{
					poolPos[i] = nonBusCount;
					nonBusPool[nonBusCount++] = i;
				}

				if (sc.Sim_IsReady())
				{
					queued[i] = true;
					readyQueue.Enqueue(i);
				}
			}

			SimChip[] ordered = new SimChip[n];
			int writePos = n;

			void RemoveFromPool(int idx)
			{
				int pos = poolPos[idx];
				if (isBus[idx])
				{
					int last = busPool[--busCount];
					busPool[pos] = last;
					poolPos[last] = pos;
				}
				else
				{
					int last = nonBusPool[--nonBusCount];
					nonBusPool[pos] = last;
					poolPos[last] = pos;
				}
			}

			while (writePos > 0)
			{
				int nextIdx;
				if (readyQueue.Count > 0)
				{
					nextIdx = readyQueue.Dequeue();
					if (visited[nextIdx]) continue;
				}
				else if (nonBusCount > 0)
				{
					nextIdx = nonBusPool[rng.Next(0, nonBusCount)];
				}
				else
				{
					nextIdx = busPool[rng.Next(0, busCount)];
				}

				visited[nextIdx] = true;
				RemoveFromPool(nextIdx);

				SimChip nextSubChip = subChips[nextIdx];
				ordered[--writePos] = nextSubChip;

				if (nextSubChip.ChipType == ChipType.Custom)
				{
					if (!(useCaching && !nextSubChip.isOnViewPath && !nextSubChip.SubChipsBuilt && nextSubChip.TryProcessingFromCache()))
					{
						if (!nextSubChip.SubChipsBuilt) nextSubChip.EnsureSubChipsBuilt(activeLibrary);
						StepChipReorder(nextSubChip);
					}
				}
				else ProcessBuiltinChip(nextSubChip);

				nextSubChip.Sim_PropagateOutputs();

				SimPin[] outputs = nextSubChip.OutputPins;
				for (int o = 0; o < outputs.Length; o++)
				{
					SimPin[] targets = outputs[o].ConnectedTargetPins;
					for (int t = 0; t < targets.Length; t++)
					{
						SimPin target = targets[t];
						if (!target.isInput || target.parentChip == null) continue;
						if (origIndex.TryGetValue(target.parentChip, out int ti) && !visited[ti] && !queued[ti] && target.parentChip.Sim_IsReady())
						{
							queued[ti] = true;
							readyQueue.Enqueue(ti);
						}
					}
				}
			}

			Array.Copy(ordered, subChips, n);
		}

		static int ChooseNextSubChip(SimChip[] subChips, int num)
		{
			bool noSubChipsReady = true;
			bool isNonBusChipRemaining = false;
			int nextSubChipIndex = -1;

			// Step 2) Loop over all subchips not yet processed this frame, and process them if they are ready
			for (int i = 0; i < num; i++)
			{
				SimChip subChip = subChips[i];
				if (subChip.Sim_IsReady())
				{
					noSubChipsReady = false;
					nextSubChipIndex = i;
					break;
				}

				isNonBusChipRemaining |= !ChipTypeHelper.IsBusOriginType(subChip.ChipType);
			}

			// Step 4) if no sub chip is ready to be processed, pick one at random (but save buses for last)
			if (noSubChipsReady)
			{
				nextSubChipIndex = rng.Next(0, num);

				// If processing in random order, save buses for last (since we must know all their inputs to display correctly)
				if (isNonBusChipRemaining)
				{
					for (int i = 0; i < num; i++)
					{
						if (!ChipTypeHelper.IsBusOriginType(subChips[nextSubChipIndex].ChipType)) break;
						nextSubChipIndex = (nextSubChipIndex + 1) % num;
					}
				}
			}

			return nextSubChipIndex;
		}

		public static void UpdateKeyboardInputFromMainThread()
		{
			SimKeyboardHelper.RefreshInputState();
		}

		public static bool RandomBool()
		{
			pcg_rngState = pcg_rngState * 747796405 + 2891336453;
			uint result = ((pcg_rngState >> (int)((pcg_rngState >> 28) + 4)) ^ pcg_rngState) * 277803737;
			result = (result >> 22) ^ result;
			return result < uint.MaxValue / 2;
		}

		static void ProcessBuiltinChip(SimChip chip)
		{
			switch (chip.ChipType)
			{
				// ---- Process Built-in chips ----
				case ChipType.Nand:
				{
                        uint nandOp = 1 ^ (chip.InputPins[0].State.a & chip.InputPins[1].State.a);

                        chip.OutputPins[0].State.a = (nandOp & 1);

                        break;
                }
				case ChipType.Clock:
				{
                        bool high = stepsPerClockTransition != 0 && ((simulationFrame / stepsPerClockTransition) & 1) == 0;
						chip.OutputPins[0].State.SmallSet((high ? Constants.LOGIC_HIGH : Constants.LOGIC_LOW));
                        break;
                }
				case ChipType.Pulse:
				{
                        const int pulseDurationIndex = 0;
                        const int pulseTicksRemainingIndex = 1;
                        const int pulseInputOldIndex = 2;

                        uint inputState = chip.InputPins[0].State.a;
                        bool pulseInputHigh = (inputState & 1) == 1;
                        uint pulseTicksRemaining = chip.InternalState[pulseTicksRemainingIndex];

                        if (pulseTicksRemaining == 0)
                        {
                            bool isRisingEdge = pulseInputHigh && chip.InternalState[pulseInputOldIndex] == 0;
                            if (isRisingEdge)
                            {
                                pulseTicksRemaining = chip.InternalState[pulseDurationIndex];
                                chip.InternalState[pulseTicksRemainingIndex] = pulseTicksRemaining;
                            }
                        }

                        uint outputState = 0;
                        if (pulseTicksRemaining > 0)
                        {
                            chip.InternalState[1]--;
                            outputState = 1;
                        }
                        else if ((inputState >> 1) != 0)
                        {
                            outputState = 0b_0000_0000_0000_0001___0000_0000_0000_0000;
                        }

                        chip.OutputPins[0].State.a = outputState;
                        chip.InternalState[pulseInputOldIndex] = pulseInputHigh ? 1u : 0;

                        break;
                    }

                /*case ChipType.Split_Pin:
                    {
                        BitArray[] bitArrays = new BitArray[chip.OutputPins.Length];
                        for (int i = 0; i < chip.OutputPins.Length; i++)
                        {
                            bitArrays[i] = chip.OutputPins[i].State;
                        }
                        PinState.SplitOneToMany(ref bitArrays, chip.InputPins[0].State);
                        break;
                    }
                case ChipType.Merge_Pin:
                    {
                        BitArray[] bitArrays = new BitArray[chip.InputPins.Length];
                        for (int i = 0; i < chip.InputPins.Length; i++)
                        {
                            bitArrays[i] = chip.InputPins[i].State;
                        }
                        PinState.MergeManyToOne(ref chip.OutputPins[0].State, bitArrays);
                        break;
                    }*/

                case ChipType.TriStateBuffer:
				{
					SimPin outputPin = chip.OutputPins[0];	

					if (chip.InputPins[1].State.SmallHigh()) outputPin.State.CopyFrom(in chip.InputPins[0].State);
					else outputPin.State.a = 0b_0000_0000_0000_0001___0000_0000_0000_0000;

					break;
				}
				case ChipType.Key:
				{
					bool isHeld = SimKeyboardHelper.KeyIsHeld(chip.InternalState[0]);
					chip.OutputPins[0].State.SmallSet(isHeld ? Constants.LOGIC_HIGH : Constants.LOGIC_LOW);
					break;
				}
				case ChipType.DisplayRGB:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State.GetShortValues();
					bool writePin = chip.InputPins[5].State.SmallHigh();
					bool clockPin = chip.InputPins[7].State.SmallHigh();

					bool isRisingEdge = clockPin && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockPin ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (chip.InputPins[4].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (writePin)
						{
							uint data = (chip.InputPins[1].State.GetShortValues() | (chip.InputPins[2].State.GetShortValues() << 4) | (chip.InputPins[3].State.GetShortValues() << 8));
							chip.InternalState[addressPin + addressSpace] = data;
						}

						// Copy back-buffer to display buffer
						if (chip.InputPins[6].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					uint colData = chip.InternalState[addressPin];
					chip.OutputPins[0].State.SetShort((ushort)(colData & 0b1111));//red
					chip.OutputPins[1].State.SetShort((ushort)((colData >> 4) & 0b1111));//green
					chip.OutputPins[2].State.SetShort((ushort)((colData >> 8) & 0b1111)	);//blue


                    break;
				}
				case ChipType.DisplayRGB8BitColor:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State.GetShortValues();
					bool writePin = chip.InputPins[5].State.SmallHigh();
					bool clockPin = chip.InputPins[7].State.SmallHigh();

					bool isRisingEdge = clockPin && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockPin ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (chip.InputPins[4].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (writePin)
						{
							uint data = (chip.InputPins[1].State.GetShortValues() | (chip.InputPins[2].State.GetShortValues() << 8) | (chip.InputPins[3].State.GetShortValues() << 16));
							chip.InternalState[addressPin + addressSpace] = data;
						}

						// Copy back-buffer to display buffer
						if (chip.InputPins[6].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					uint colData = chip.InternalState[addressPin];
					chip.OutputPins[0].State.SetShort((ushort)(colData & 0b11111111));//red
					chip.OutputPins[1].State.SetShort((ushort)((colData >> 8) & 0b11111111));//green
					chip.OutputPins[2].State.SetShort((ushort)((colData >> 16) & 0b11111111));//blue


                    break;
				}
				case ChipType.DisplayRGBTouch:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State.GetShortValues();
					bool writePin = chip.InputPins[5].State.SmallHigh();
					bool clockPin = chip.InputPins[7].State.SmallHigh();

					bool isRisingEdge = clockPin && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockPin ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (chip.InputPins[4].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (writePin)
						{
							uint data = (chip.InputPins[1].State.GetShortValues() | (chip.InputPins[2].State.GetShortValues() << 4) | (chip.InputPins[3].State.GetShortValues() << 8));
							chip.InternalState[addressPin + addressSpace] = data;
						}

						// Copy back-buffer to display buffer
						if (chip.InputPins[6].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					uint colData = chip.InternalState[addressPin];
					chip.OutputPins[0].State.SetShort((ushort)(colData & 0b1111));//red
					chip.OutputPins[1].State.SetShort((ushort)((colData >> 4) & 0b1111));//green
					chip.OutputPins[2].State.SetShort((ushort)((colData >> 8) & 0b1111)	);//blue


                    break;
				}
				case ChipType.DisplayRGBTouch8BitColor:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State.GetShortValues();
					bool writePin = chip.InputPins[5].State.SmallHigh();
					bool clockPin = chip.InputPins[7].State.SmallHigh();

					bool isRisingEdge = clockPin && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockPin ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (chip.InputPins[4].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (writePin)
						{
							uint data = (chip.InputPins[1].State.GetShortValues() | (chip.InputPins[2].State.GetShortValues() << 8) | (chip.InputPins[3].State.GetShortValues() << 16));
							chip.InternalState[addressPin + addressSpace] = data;
						}

						// Copy back-buffer to display buffer
						if (chip.InputPins[6].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					uint colData = chip.InternalState[addressPin];
					chip.OutputPins[0].State.SetShort((ushort)(colData & 0b11111111));//red
					chip.OutputPins[1].State.SetShort((ushort)((colData >> 8) & 0b11111111));//green
					chip.OutputPins[2].State.SetShort((ushort)((colData >> 16) & 0b11111111));//blue


                    break;
				}
				case ChipType.DisplayDot:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State.GetShortValues();
					bool clockPin = chip.InputPins[5].State.SmallHigh();

					// Detect clock rising edge
					bool isRisingEdge = clockPin && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockPin ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (chip.InputPins[2].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (chip.InputPins[3].State.SmallHigh())
						{
							uint data = (uint)(chip.InputPins[1].State.SmallHigh() ? 1 : 0);
							chip.InternalState[addressPin + addressSpace] = data;
						}

						// Copy back-buffer to display buffer
						if (chip.InputPins[4].State.SmallHigh())
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					chip.OutputPins[0].State.SmallSet(chip.InternalState[addressPin]);
					break;
				}
				case ChipType.dev_Ram_8Bit:
				{
					uint addressPin = chip.InputPins[0].State.GetShortValues();

					// Detect clock rising edge
					bool clockHigh = chip.InputPins[4].State.SmallHigh();
					bool isRisingEdge = clockHigh && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockHigh ? 1u : 0;

					// Write/Reset on rising edge
					if (isRisingEdge)
					{
						if (chip.InputPins[3].State.SmallHigh())
						{
							for (int i = 0; i < 256; i++)
							{
								chip.InternalState[i] = 0;
							}
						}
						else if (chip.InputPins[2].State.SmallHigh())
						{
							chip.InternalState[addressPin] = chip.InputPins[1].State.GetShortValues();
						}
					}

					// Output data at current address
					chip.OutputPins[0].State.SetShort((ushort)chip.InternalState[addressPin]);

					break;
				}
				case ChipType.Rom_256x16:
				{
					const uint mask = 0x00ff;
					uint address = chip.InputPins[0].State.GetShortValues();
					uint data = chip.InternalState[address];

					chip.OutputPins[0].State.SetShort((data>>8) & mask);
					chip.OutputPins[1].State.SetShort(data & mask);
			
                    break;
				}

				case ChipType.EEPROM_256x16:
				{
                    const uint mask = 0x00ff;
					uint address = chip.InputPins[0].State.GetShortValues();
                    bool isWriting = chip.InputPins[3].State.SmallHigh();
                    bool clockHigh = chip.InputPins[4].State.SmallHigh();
                    bool isRisingEdge = clockHigh && chip.InternalState[^1] == 0;
                    chip.InternalState[^1] = clockHigh ? 1u : 0;


					if (isWriting && isRisingEdge)
					{
							uint writeData = (ushort)(((chip.InputPins[1].State.GetShortValues() & mask) << 8) | (chip.InputPins[2].State.GetShortValues() & mask));
						chip.InternalState[address] = writeData;
						Project.ActiveProject.NotifyRomContentsEditedRuntime(chip);
					}
          
            		uint data = chip.InternalState[address];
            		chip.OutputPins[0].State.SetShort((data >> 8) & mask);
					chip.OutputPins[1]. State.SetShort(data & mask);
            		break;
                }

				case ChipType.Buzzer:
				{
					int freqIndex = (int)chip.InputPins[0].State.GetShortValues();
					uint volumeIndex = chip.InputPins[1].State.GetShortValues();
					audioState.RegisterNote(freqIndex, volumeIndex);
					break;
				}
				case ChipType.SPS:
				{
					double tps = Project.ActiveProject.simAvgTicksPerSec;
					ushort sps = (ushort)tps;
					ushort spc = (ushort)stepsPerClockTransition;

					chip.OutputPins[3].State.SmallSet((uint)(tps >= 65536 ? 1 : 0));
					chip.OutputPins[2].State.SmallSet((uint)(stepsPerClockTransition > 65535 ? 1 : 0));
					chip.OutputPins[1].State.SetShort(sps);
					chip.OutputPins[0].State.SetShort(spc);
					break;
				}
				case ChipType.RTC:
				{
					if (cachedRtcFrame != simulationFrame)
					{
						cachedRtcFrame = simulationFrame;
						cachedRtcUnixTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
					}
					chip.OutputPins[0].State.SetMedium(cachedRtcUnixTime, 0);
					break;
				}
				case ChipType.Constant_8Bit:
				{
					chip.OutputPins[0].State.SetShort((ushort)chip.InternalState[0]);
					break;
				}

				case ChipType.Split_Pin:
				{ 
					chip.InputPins[0].State.HandleSplit(ref chip.OutputPins);
						break;
				}
				case ChipType.Detector:
				{
					uint state = chip.InputPins[0].State.GetSmallTristatedValue();
					chip.OutputPins[0].State.SmallSet(1 << 16);
                    chip.OutputPins[1].State.SmallSet(1 << 16);
					chip.OutputPins[2].State.SmallSet(1 << 16);
					chip.OutputPins[state].State.SmallSet(1);
					break;
				}

				case ChipType.Merge_Pin:
				{	
					chip.OutputPins[0].State.HandleMerge(chip.InputPins);
					break;
				}

				// ---- Bus types ----
				default:
				{
					if (ChipTypeHelper.IsBusOriginType(chip.ChipType))
					{
						SimPin inputPin = chip.InputPins[0];
						chip.OutputPins[0].State.CopyFrom(in inputPin.State);
					}

					break;
				}
			}
		}

		internal static ChipLibrary activeLibrary;

		public static void OrderSingleChip(SimChip chip)
		{
			if (chip == null || !chip.SubChipsBuilt) return;
			OrderSubChipsUnchecked(chip);
		}

		internal static void OrderSubChipsUnchecked(SimChip chip)
		{
			StepChipReorder(chip);
			chip.ResetReceivedFlagsOnAllPins();
		}

		public static SimChip BuildSimChip(ChipDescription chipDesc, ChipLibrary library)
		{
			return BuildSimChip(chipDesc, library, -1, null);
		}

		public static SimChip BuildSimChip(ChipDescription chipDesc, ChipLibrary library, int subChipID, uint[] internalState)
		{
			activeLibrary = library;
			return BuildSimChipRecursive(chipDesc, library, subChipID, internalState, isRoot: true);
		}

		sealed class BuildWiringScratch
		{
			public readonly List<(SimPin src, SimPin dst, SimChip dstChip)> Edges = new();
			public readonly Dictionary<SimPin, int> Fanout = new();
			public readonly Dictionary<SimPin, int> WriteCursor = new();
			public readonly Dictionary<int, SimChip> SubById = new();

			public void Clear()
			{
				Edges.Clear();
				Fanout.Clear();
				WriteCursor.Clear();
				SubById.Clear();
			}
		}

		[ThreadStatic] static BuildWiringScratch buildScratch;

		internal static SimChip[] BuildSubChipsForExistingChip(SimChip existingChip, ChipDescription chipDesc, ChipLibrary library)
		{
			SimChip[] subchips = chipDesc.SubChips.Length == 0 ? Array.Empty<SimChip>() : new SimChip[chipDesc.SubChips.Length];
			for (int i = 0; i < chipDesc.SubChips.Length; i++)
			{
				SubChipDescription subchipDesc = chipDesc.SubChips[i];
				ChipDescription subchipFullDesc = library.GetChipDescription(subchipDesc.Name);
				subchips[i] = BuildSimChipRecursive(subchipFullDesc, library, subchipDesc.ID, subchipDesc.InternalData, isRoot: false);
			}
			WireChipInternal(existingChip, subchips, chipDesc.Wires);
			return subchips;
		}

		// Recursively build full representation of chip from its description for simulation.
		static SimChip BuildSimChipRecursive(ChipDescription chipDesc, ChipLibrary library, int subChipID, uint[] internalState, bool isRoot)
		{
			bool canCollapse = useCaching
				&& !isRoot
				&& chipDesc.ChipType == ChipType.Custom
				&& (chipDesc.Displays == null || chipDesc.Displays.Length == 0);

			if (canCollapse && SimChip.TryGetCachedLut(chipDesc.Name, out SimChip.FlatLUT existingLut))
			{
				SimChip collapsed = new(chipDesc, subChipID, internalState, Array.Empty<SimChip>());
				collapsed.MarkCollapsedWithLut(existingLut);
				return collapsed;
			}

			// Recursively create subchips
			SimChip[] subchips = chipDesc.SubChips.Length == 0 ? Array.Empty<SimChip>() : new SimChip[chipDesc.SubChips.Length];

			for (int i = 0; i < chipDesc.SubChips.Length; i++)
			{
				SubChipDescription subchipDesc = chipDesc.SubChips[i];
				ChipDescription subchipFullDesc = library.GetChipDescription(subchipDesc.Name);
				subchips[i] = BuildSimChipRecursive(subchipFullDesc, library, subchipDesc.ID, subchipDesc.InternalData, isRoot: false);
			}

			SimChip simChip = new(chipDesc, subChipID, internalState, subchips);
			WireChipInternal(simChip, subchips, chipDesc.Wires);

			// Eagerly build the LUT on the first cacheable non-root copy and immediately drop its subtree.
			if (canCollapse && simChip.CanCache())
			{
				int savedFrame = simulationFrame;
				OrderSingleChip(simChip);
				simChip.EnsureLutLoaded();
				simulationFrame = savedFrame;
				if (simChip.IsLutCached)
				{
					simChip.MarkCollapsedWithLut(simChip.CurrentLut);
				}
			}

			return simChip;
		}

		static void WireChipInternal(SimChip simChip, SimChip[] subchips, WireDescription[] wires)
		{
			// Two-pass O(W) wiring to avoid O(N) lookups and O(fanout^2) Array.Resize churn.
			int wireCount = wires.Length;
			if (wireCount == 0) return;

			BuildWiringScratch scratch = buildScratch ??= new BuildWiringScratch();
			scratch.Clear();

			bool useDict = subchips.Length >= 8;
			if (useDict)
			{
				for (int i = 0; i < subchips.Length; i++)
				{
					scratch.SubById[subchips[i].ID] = subchips[i];
				}
			}

			for (int i = 0; i < wireCount; i++)
			{
				WireDescription w = wires[i];
				if (!ResolvePinLocal(simChip, subchips, useDict ? scratch.SubById : null, w.SourcePinAddress, out SimPin src, out _))
					continue;
				if (!ResolvePinLocal(simChip, subchips, useDict ? scratch.SubById : null, w.TargetPinAddress, out SimPin dst, out SimChip dstChip))
					continue;

				scratch.Edges.Add((src, dst, dstChip));
				scratch.Fanout.TryGetValue(src, out int c);
				scratch.Fanout[src] = c + 1;
			}

			foreach (var kvp in scratch.Fanout)
			{
				kvp.Key.ConnectedTargetPins = new SimPin[kvp.Value];
			}

			for (int i = 0; i < scratch.Edges.Count; i++)
			{
				var (src, dst, dstChip) = scratch.Edges[i];
				scratch.WriteCursor.TryGetValue(src, out int cursor);
				src.ConnectedTargetPins[cursor] = dst;
				scratch.WriteCursor[src] = cursor + 1;

				dst.numInputConnections++;
				if (dst.numInputConnections == 1 && dstChip != null)
				{
					dstChip.numConnectedInputs++;
				}
			}
		}

		static bool ResolvePinLocal(SimChip parent, SimChip[] subchips, Dictionary<int, SimChip> subById, PinAddress address, out SimPin foundPin, out SimChip foundChip)
		{
			SimChip sub = null;
			if (subById != null)
			{
				subById.TryGetValue(address.PinOwnerID, out sub);
			}
			else
			{
				for (int i = 0; i < subchips.Length; i++)
				{
					if (subchips[i].ID == address.PinOwnerID)
					{
						sub = subchips[i];
						break;
					}
				}
			}

			if (sub != null)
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

			for (int i = 0; i < parent.InputPins.Length; i++)
			{
				if (parent.InputPins[i].ID == address.PinOwnerID)
				{
					foundPin = parent.InputPins[i];
					foundChip = null;
					return true;
				}
			}
			for (int i = 0; i < parent.OutputPins.Length; i++)
			{
				if (parent.OutputPins[i].ID == address.PinOwnerID)
				{
					foundPin = parent.OutputPins[i];
					foundChip = null;
					return true;
				}
			}

			foundPin = null;
			foundChip = null;
			return false;
		}

		public static void AddPin(SimChip simChip, int pinID, bool isInputPin, PinBitCount pinBitCount)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddPin,
				modifyTarget = simChip,
				simPinToAdd = new SimPin(pinID, isInputPin, simChip, pinBitCount),
				pinIsInputPin = isInputPin
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemovePin(SimChip simChip, int pinID)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemovePin,
				modifyTarget = simChip,
				removePinID = pinID
			};
			modificationQueue.Enqueue(command);
		}

		public static void AddSubChip(SimChip simChip, ChipDescription desc, ChipLibrary chipLibrary, int subChipID, uint[] subChipInternalData)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddSubchip,
				modifyTarget = simChip,
				chipDesc = desc,
				lib = chipLibrary,
				subChipID = subChipID,
				subChipInternalData = subChipInternalData
			};
			modificationQueue.Enqueue(command);
		}

		public static void AddConnection(SimChip simChip, PinAddress source, PinAddress target)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddConnection,
				modifyTarget = simChip,
				sourcePinAddress = source,
				targetPinAddress = target
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemoveConnection(SimChip simChip, PinAddress source, PinAddress target)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemoveConnection,
				modifyTarget = simChip,
				sourcePinAddress = source,
				targetPinAddress = target
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemoveSubChip(SimChip simChip, int id)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemoveSubChip,
				modifyTarget = simChip,
				removeSubChipID = id
			};
			modificationQueue.Enqueue(command);
		}

		// Note: this should only be called from the sim thread
		public static void ApplyModifications()
		{
			while (modificationQueue.Count > 0)
			{
				needsOrderPass = true;

				if (modificationQueue.TryDequeue(out SimModifyCommand cmd))
				{
					if (cmd.type == SimModifyCommand.ModificationType.AddSubchip)
					{
						SimChip newSubChip = BuildSimChip(cmd.chipDesc, cmd.lib, cmd.subChipID, cmd.subChipInternalData);
						cmd.modifyTarget.AddSubChip(newSubChip);
					}
					else if (cmd.type == SimModifyCommand.ModificationType.RemoveSubChip)
					{
						cmd.modifyTarget.RemoveSubChip(cmd.removeSubChipID);
					}
					else if (cmd.type == SimModifyCommand.ModificationType.AddConnection)
					{
						cmd.modifyTarget.AddConnection(cmd.sourcePinAddress, cmd.targetPinAddress);
					}
					else if (cmd.type == SimModifyCommand.ModificationType.RemoveConnection)
					{
						cmd.modifyTarget.RemoveConnection(cmd.sourcePinAddress, cmd.targetPinAddress); //
					}
					else if (cmd.type == SimModifyCommand.ModificationType.AddPin)
					{
						cmd.modifyTarget.AddPin(cmd.simPinToAdd, cmd.pinIsInputPin);
					}
					else if (cmd.type == SimModifyCommand.ModificationType.RemovePin)
					{
						cmd.modifyTarget.RemovePin(cmd.removePinID);
					}
				}
			}
		}

		public static void Reset()
		{
			simulationFrame = 0;
			cachedRtcFrame = -1;
			modificationQueue?.Clear();
			stopwatch.Restart();
			elapsedSecondsOld = 0;
		}

		struct SimModifyCommand
		{
			public enum ModificationType
			{
				AddSubchip,
				RemoveSubChip,
				AddConnection,
				RemoveConnection,
				AddPin,
				RemovePin
			}

			public ModificationType type;
			public SimChip modifyTarget;
			public ChipDescription chipDesc;
			public ChipLibrary lib;
			public int subChipID;
			public uint[] subChipInternalData;
			public PinAddress sourcePinAddress;
			public PinAddress targetPinAddress;
			public SimPin simPinToAdd;
			public bool pinIsInputPin;
			public int removePinID;
			public int removeSubChipID;
		}
	}
}
