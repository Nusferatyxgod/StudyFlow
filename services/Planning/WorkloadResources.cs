record WorkloadResources(CatalogItem?[] Groups, CatalogItem[] Teachers, bool MissingSubject, bool MissingEquipment)
{
    internal bool HasMissingReferences => MissingSubject || MissingEquipment || Groups.Any(group => group is null);

    internal static WorkloadResources Resolve(WorkloadInput input, Dictionary<string, CatalogItem[]> data) => new(
        input.Participants.Select(p => data["groups"].FirstOrDefault(g => g.Id == p.GroupId)).ToArray(),
        data["teachers"].Where(teacher => input.TeacherIds.Contains(teacher.Id) && teacher.SubjectIds.Contains(input.SubjectId))
            .OrderBy(teacher => teacher.Name).ThenBy(teacher => teacher.Id).ToArray(),
        !data["subjects"].Any(subject => subject.Id == input.SubjectId),
        input.EquipmentIds.Any(id => !data["equipment"].Any(equipment => equipment.Id == id)));

    internal static bool MeetsEquipment(WorkloadInput workload, CatalogItem room) =>
        workload.EquipmentIds.Length == 0 || room.EquipmentKnown && workload.EquipmentIds.All(room.EquipmentIds.Contains);

    internal CatalogItem[] MatchRooms(WorkloadInput workload, CatalogItem[] rooms, bool allowUnverified)
    {
        var eligible = new List<(CatalogItem Room, bool Unverified)>();
        foreach (var room in rooms)
            if (MeetsEquipment(workload, room) && CapacityPolicy.Allows(Groups, room, allowUnverified, out var unverified))
                eligible.Add((room, unverified));
        return eligible.OrderBy(item => item.Unverified).ThenBy(item => item.Room.Name).ThenBy(item => item.Room.Id)
            .Select(item => item.Room).ToArray();
    }
}
