using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Reflection;
using System.Reflection.Emit;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using HarmonyLib;
using SmartMedicine.Compatibility;
using SmartMedicine.Compatibility.CombatExtended;

namespace SmartMedicine
{
	public class Building_TempTendSpot : Building_Bed
	{
		private static int idleTicksBeforeRemoval = GenDate.TicksPerHour;
		private int lastUsedTick = Find.TickManager.TicksGame;
		private bool released;

		public override string GetInspectString()
		{
			return DescriptionDetailed.TrimEndNewlines();
		}

		public override IEnumerable<Gizmo> GetGizmos()
		{
			foreach (Gizmo g in base.GetGizmos())
				yield return g;

			yield return new Command_Action()
			{
				defaultLabel = "DesignatorCancel".Translate(),
				defaultDesc = "TD.RemoveTempTendDesc".Translate(),
				icon = ContentFinder<Texture2D>.Get("UI/Designators/Cancel", true),
				hotKey = KeyBindingDefOf.Designator_Cancel,
				action = () => this.Destroy()
			};
		}

		public override void SpawnSetup(Map map, bool respawningAfterLoad)
		{
			base.SpawnSetup(map, respawningAfterLoad);

			// Clear ForPrisoners after deciding to lay down in a prison; on load, keep the saved owner type.
			if (!respawningAfterLoad)
				ForOwnerType = BedOwnerType.Colonist;
		}

		public override void TickRare()
		{
			base.TickRare();
			var tick = Find.TickManager.TicksGame;
			if (AnyOccupants || Map?.reservationManager.IsReserved(this) is true)
			{
				lastUsedTick = tick;
				released = false;
				return;
			}

			if (released || tick - lastUsedTick > idleTicksBeforeRemoval)
				Destroy();
		}

		// A lie-down job ended; remove the spot on the next rare tick unless someone still lies on it or has reserved it.
		public void Release() => released = true;

		public override void ExposeData()
		{
			base.ExposeData();
			Scribe_Values.Look(ref lastUsedTick, "lastUsedTick", Find.TickManager.TicksGame);
			Scribe_Values.Look(ref released, "released");
		}
	}

	[HarmonyPatch(typeof(WorkGiver_Tend))]
	[HarmonyPatch("GoodLayingStatusForTend")]
	static class GoodLayingStatusForTend_Patch
	{
		public static void Postfix(Pawn patient, Pawn doctor, ref bool __result)
		{
			if (!__result)
				__result = Mod.settings.FieldTendingActive(patient, doctor, requireTendPosture: true);
		}
	}

	[HarmonyPatch(typeof(JobDriver_TendPatient), "MakeNewToils")]
	static class TendPatient_CheckEachTendPatch
	{
		[HarmonyPostfix]
		public static IEnumerable<Toil> Postfix(IEnumerable<Toil> __result, JobDriver_TendPatient __instance)
		{
			bool shouldCheck = false;
			bool attemptedMedicineRecovery = false;

			__instance.AddEndCondition(delegate
			{
				if (!shouldCheck)
				{
					return JobCondition.Ongoing;
				}

				var doctor = __instance.GetActor();
				var patient = __instance.job?.targetA.Pawn;
				if (doctor == null || patient == null)
				{
					return JobCondition.Ongoing;
				}

				if (WorkGiver_Tend.GoodLayingStatusForTend(patient, doctor))
				{
					shouldCheck = false;
					return JobCondition.Ongoing;
				}

				if (!attemptedMedicineRecovery)
				{
					attemptedMedicineRecovery = true;
					TryRecoverMedicine(doctor, patient, __instance.job);
				}

				return JobCondition.Succeeded;
			});

			foreach (var toil in __result)
			{
				if (toil != null && string.Equals(toil.debugName, "FinalizeTend", StringComparison.Ordinal))
				{
					toil.AddFinishAction(delegate
					{
						var pawn = __instance.job?.targetA.Pawn;
						if (pawn == null)
							return;
						shouldCheck =  pawn.IsPlayerControlled && pawn.Downed;
					});
				}

				yield return toil;
			}
		}

		private static void TryRecoverMedicine(Pawn doctor, Pawn patient, Job job)
		{
			if (!Mod.settings.useDoctorMedicine)
				return;
			
			if (doctor?.carryTracker == null || job == null)
			{
				return;
			}

			Thing medicine = job.targetB.Thing;
			if (medicine == null || medicine.DestroyedOrNull())
			{
				return;
			}

			if (doctor.carryTracker.CarriedThing != medicine)
			{
				return;
			}

			if (doctor.inventory != null && doctor.carryTracker.CarriedThing != null)
			{
				var carriedThing = doctor.carryTracker.CarriedThing;
				doctor.carryTracker.innerContainer.TryTransferToContainer(carriedThing, doctor.inventory.innerContainer,
					carriedThing.stackCount);
			}
		}
	}
	
	[HarmonyPatch(typeof(WorkGiver_Tend), "HasJobOnThing")]
	public static class NeedTendBeforeStatusForTend
	{
		// Move the tend-needed branch in WorkGiver_Tend.cs:29 ahead of the laying-status branch.
		public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var code = instructions.ToList();
			var layingStatus = AccessTools.Method(typeof(WorkGiver_Tend), nameof(WorkGiver_Tend.GoodLayingStatusForTend));
			var needsTending = AccessTools.Method(typeof(HealthAIUtility), nameof(HealthAIUtility.ShouldBeTendedNowByPlayer));
			var matcher = new CodeMatcher(code).MatchStartForward(
				new CodeMatch(instruction => instruction.IsLdloc()),
				new CodeMatch(instruction => instruction.IsLdarg(1)),
				new CodeMatch(instruction => instruction.Calls(layingStatus)),
				new CodeMatch(IsBranchOnFalse),
				new CodeMatch(instruction => instruction.IsLdloc()),
				new CodeMatch(instruction => instruction.Calls(needsTending)),
				new CodeMatch(IsBranchOnFalse));
			if (!matcher.IsValid || !CanSwapChecks(code, matcher.Pos))
			{
				Verse.Log.Warning("[Smart Medicine] WorkGiver_Tend.HasJobOnThing's tend-needed check could not be moved. Another work-giver transpiler may have changed the checks.");
				return code;
			}

			var start = matcher.Pos;
			var tendNeededCheck = code.GetRange(start + 4, 3);
			code.RemoveRange(start + 4, 3);
			tendNeededCheck[0].labels.AddRange(code[start].labels);
			code[start].labels.Clear();
			code.InsertRange(start, tendNeededCheck);
			return code;
		}

		private static bool IsBranchOnFalse(CodeInstruction instruction)
		{
			return instruction.opcode == OpCodes.Brfalse || instruction.opcode == OpCodes.Brfalse_S;
		}

		private static bool CanSwapChecks(List<CodeInstruction> code, int start)
		{
			return code[start].LocalIndex() == code[start + 4].LocalIndex() &&
			       Equals(code[start + 3].operand, code[start + 6].operand) &&
			       code[start].blocks.Count == 0 &&
			       !code.Skip(start + 1).Take(6).Any(instruction => instruction.labels.Count != 0 || instruction.blocks.Count != 0);
		}
	}

	[DefOf]
	[HarmonyPatch(typeof(JobGiver_PatientGoToBed), "TryGiveJob")]
	public static class UseTempSleepSpot
	{
		public static ThingDef TempSleepSpot;

		public static Job LayDownInPlace(Pawn pawn, JobGiver_PatientGoToBed giver)
		{
			if (Mod.settings.FieldTendingActive(pawn))
			{
				Building_Bed tempTendSpot = pawn.Position.GetThingList(pawn.Map).FirstOrDefault(t => t.def == TempSleepSpot) as Building_Bed;
				bool created = false;
				if (tempTendSpot == null &&
					!GenSpawn.WouldWipeAnythingWith(pawn.Position, Rot4.North, TempSleepSpot, pawn.Map, t => true))
				{
					created = true;
					tempTendSpot = ThingMaker.MakeThing(TempSleepSpot) as Building_Bed;

					GenSpawn.Spawn(tempTendSpot, pawn.Position, pawn.Map, WipeMode.FullRefund);
					tempTendSpot.Medical = true;

					Log.Message($"Creating bed {tempTendSpot} for {pawn} at {pawn.Position}");
				}

				// A slave can only use a slave bed.
				if (tempTendSpot != null && !tempTendSpot.AnyOccupants)
					tempTendSpot.ForOwnerType = pawn.IsSlave ? BedOwnerType.Slave : BedOwnerType.Colonist;

				// A LayDown the patient can't start fails at once and the giver loops ("10 jobs in one tick").
				if (tempTendSpot == null)
					return null;
				if (!RestUtility.CanUseBedNow(tempTendSpot, pawn, false, allowMedBedEvenIfSetToNoCare: true))
				{
					if (created)
						tempTendSpot.Destroy();
					return null;
				}

				return new Job(JobDefOf.LayDown, tempTendSpot);
			}
			else return null;
		}
		public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			//Replace any NULL after FindBedFor with above LayDownInPlace

			//public static Building_Bed FindBedFor(Pawn sleeper, Pawn traveler, bool checkSocialProperness, bool ignoreOtherReservations = false, GuestStatus? guestStatus = null)
			MethodInfo FindBedForInfo = AccessTools.Method(
				typeof(RestUtility), nameof(RestUtility.FindBedFor), new Type[]
				{typeof(Pawn), typeof(Pawn), typeof(bool), typeof(bool), typeof(GuestStatus?)});

			MethodInfo LayDownInPlaceInfo = AccessTools.Method(
				typeof(UseTempSleepSpot), nameof(LayDownInPlace));

			bool lookedForBed = false;
			foreach (CodeInstruction instruction in instructions)
			{
				if (instruction.Calls(FindBedForInfo))
					lookedForBed = true;

				if (lookedForBed &&
					instruction.opcode == OpCodes.Ldnull)
				{
					yield return new CodeInstruction(OpCodes.Ldarg_1);//Pawn
					yield return new CodeInstruction(OpCodes.Ldarg_0);//JobGiver
					yield return new CodeInstruction(OpCodes.Call, LayDownInPlaceInfo); //LayDownInPlace(Pawn, JobGiver)
				}
				else
					yield return instruction;
			}
		}
	}

	[HarmonyPatch(typeof(JobDriver_LayDown), "MakeNewToils")]
	public static class CleanUpTempBeds
	{
		public static void Prefix(JobDriver_LayDown __instance)
		{
			// Finish actions also run when the job is only suspended or replaced on the same spot, so don't destroy here.
			__instance.AddFinishAction(delegate (JobCondition _)
			{
				if (__instance.Bed is Building_TempTendSpot { Destroyed: false } spot)
					spot.Release();
			});
		}
	}


	[HarmonyPatch(typeof(FeedPatientUtility))]
	[HarmonyPatch("ShouldBeFed")]
	static class ShouldBeFed_Patch
	{
		public static bool InBed_Patch(Pawn pawn)
		{
			return pawn.InBed() || Mod.settings.FieldTendingActive(pawn);
		}
		public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			MethodInfo InBedInfo = AccessTools.Method(
				typeof(RestUtility), nameof(RestUtility.InBed));

			MethodInfo InBed_PatchInfo = AccessTools.Method(
				typeof(ShouldBeFed_Patch), nameof(InBed_Patch));
			
			foreach (CodeInstruction instruction in instructions)
			{
				if (instruction.Calls(InBedInfo))
					yield return new CodeInstruction(OpCodes.Call, InBed_PatchInfo);
				else
					yield return instruction;
			}
		}
	}

	public static class FieldTendingUtility
	{
		private const int quickReturn = 625;
		public static int TicksUntilDead(Pawn patient)
		{
			if (patient?.health == null || patient?.health.Dead is true)
				return int.MaxValue;

			var ticksUntilDeath = HealthUtility.TicksUntilDeathDueToBloodLoss(patient);
			
			// Close enough to death, exact number doesn't matter
			if (ticksUntilDeath < quickReturn)
				return ticksUntilDeath;

			foreach (var hediff in patient.health.hediffSet.GetHediffsTendable())
			{
				if (hediff.TryGetComp<HediffComp_DisappearsAndKills>() is { } disappearKills)
				{
					var ticks = disappearKills.EffectiveTicksToDisappear;

					if (ticks < quickReturn)
						return ticks;

					if (ticks < ticksUntilDeath)
					{
						ticksUntilDeath = ticks;
						continue;
					}
				}

				// Kill at Severity
				if(!hediff.IsLethal)
					continue;
				
				if (hediff is HediffWithComps hediffWithComps)
				{
					var severityPerDay = hediffWithComps.comps
						.OfType<HediffComp_SeverityModifierBase>()
						.Sum(c => c.SeverityChangePerDay());

					if (severityPerDay <= 0f)
						continue;

					var remainingSeverity = hediff.def.lethalSeverity - hediff.Severity;
					if (remainingSeverity <= 0f)
						return 0;

					var ticks = Mathf.CeilToInt(remainingSeverity / severityPerDay * GenDate.TicksPerDay);
					if(ticks < quickReturn)
						return ticks;
					if(ticks < ticksUntilDeath) 
						ticksUntilDeath = ticks;
				}
			}

			return ticksUntilDeath;
		}

		public static int DistanceTo(Thing t1, Thing t2, Pawn pather)
		{
			if (pather != null)
			{
				var realPath = pather.Map.pathFinder.FindPathNow(t1.Position, t2.Position, pather);
				var actualDistance = realPath?.Found is true ? realPath.TotalCost : 0f;
				realPath?.ReleaseToPool();
				if(actualDistance > 0f)
					return (int)actualDistance;
			}
			return (t1.Position - t2.Position).LengthManhattan;
		}

		public static int DistanceTo(Thing t, Thing t1, Thing t2, Pawn pather)
		{
			return DistanceTo(t, t1, pather) + DistanceTo(t, t2, pather);
		}
	}
}
