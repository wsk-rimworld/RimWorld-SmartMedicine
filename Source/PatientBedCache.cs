using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace SmartMedicine;

static class PatientBedCache {
	const int MedicalBedRefreshTicks = 120;
	const int FallbackRefreshTicks = 30;
	static readonly ConditionalWeakTable<Map, ConditionalWeakTable<Pawn, BedSearch>> searchesByMap = new();

	internal static Building_Bed FindBed(Pawn patient) {
		var searches = searchesByMap.GetOrCreateValue(patient.Map);
		return searches.GetOrCreateValue(patient).FindBed(patient, Find.TickManager.TicksGame);
	}

	sealed class BedSearch {
		Building_Bed bed;
		int lastCheckedTick;
		bool medical;
		bool patientDowned;
		IntVec3 patientPosition;
		int refreshTick;

		public Building_Bed FindBed(Pawn patient, int tick) {
			if (tick < refreshTick
				&& tick >= lastCheckedTick
				&& patient.Position == patientPosition
				&& patient.Downed == patientDowned) {
				if (bed == null || lastCheckedTick == tick) { return bed; }
				if (bed.Medical == medical
					&& RestUtility.IsValidBedFor(
						bed,
						patient,
						patient,
						checkSocialProperness: !medical,
						allowMedBedEvenIfSetToNoCare: medical,
						guestStatus: patient.GuestStatus
					)) {
					lastCheckedTick = tick;
					return bed;
				}
			}

			bed = RestUtility.FindPatientBedFor(patient);
			patientPosition = patient.Position;
			patientDowned = patient.Downed;
			medical = bed?.Medical == true;
			lastCheckedTick = tick;
			refreshTick = tick + (medical ? MedicalBedRefreshTicks : FallbackRefreshTicks);
			return bed;
		}
	}
}
