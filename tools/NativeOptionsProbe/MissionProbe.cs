using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

internal static class MissionProbe
{
    private static readonly (string Name, string[] Methods, string[] Fields)[] Candidates =
    {
        ("IModContext", new[] { "get_State", "get_ModContentPath" }, Array.Empty<string>()),
        ("ModHookType", Array.Empty<string>(), new[] { "MainMenuStarted", "SpaceStarted", "DungeonStarted", "DungeonFinished", "DungeonUpdateAfterGameLoop", "BeforeSave", "BeforeSaveLoaded", "BeforeDungeonLoaded", "BeforeSpaceLoaded", "AfterSaveLoaded", "AfterDungeonLoaded", "AfterSpaceLoaded" }),
        ("SpaceGameMode", new[] { "StartMission", "PrepareRaidScreenOnStartRaid" }, Array.Empty<string>()),
        ("SpaceModeFinishedData", Array.Empty<string>(), new[] { "locationId", "mercProfileId", "ReversedMission" }),
        ("GameModeStateMachine", new[] { "SpaceModeFinished", "ProcessStartGame", "LoadLastSave", "GoToNextLocation", "RunDungeon", "DungeonFinished" }, Array.Empty<string>()),
        ("DungeonBuilder", new[] { "Create" }, Array.Empty<string>()),
        ("DungeonGameMode", new[] { "get_IsFirstLoad", "get_RaidMetadata", "get_GameCamera", "add_OnFinished", "remove_OnFinished", "FinishGame" }, Array.Empty<string>()),
        ("DungeonFinishedData", Array.Empty<string>(), new[] { "Reason", "DeathReason", "To", "TransitionType" }),
        ("GameFinishedReason", Array.Empty<string>(), new[] { "PlayerDead", "FinishReached", "LeaveStation", "LoadLastSave", "MoveNextLocation", "MissionFinished", "ExitToMainMenu", "GameOver" }),
        ("MissionSystem", new[] { "ProcessFinishedDungeonData" }, Array.Empty<string>()),
        ("SaveManager", new[] { "LoadGame", "SaveGame", "LoadMetadata", "LoadDungeon", "LoadSpace", "RemoveSlotSave", "RemoveAllDungeonSaves", "IsDungeonExist" }, Array.Empty<string>()),
        ("FileManager", new[] { "SaveFile", "LoadFile", "LoadTextFile" }, Array.Empty<string>()),
        ("ELoadResult", Array.Empty<string>(), new[] { "Success", "DungeonFileNotExists" }),
        ("SavedGameMetadata", new[] { "Serialize", "Deserialize", "get_Played", "get_LastSaved" }, new[] { "Slot", "IsAutoSave", "_playedTicks", "_lastSavedDate", "_sessionStartTime" }),
        ("ComponentsLayout", new[] { "CreateGlobalComponents", "SerializeGlobalComponents", "DeserializeGlobalComponents" }, Array.Empty<string>()),
        ("IManualSave", new[] { "OnManualSave" }, Array.Empty<string>()),
        ("IManualLoad", new[] { "OnManualLoad" }, Array.Empty<string>()),
        ("RaidMetadata", Array.Empty<string>(), null),
        ("SpaceTime", Array.Empty<string>(), new[] { "StartGameDate" }),
        ("UserMods", Array.Empty<string>(), new[] { "Values" }),
        ("UserMod", Array.Empty<string>(), null),
        ("Mission", Array.Empty<string>(), new[] { "CreationTime", "StationId", "StoryId", "IsStoryMission", "WorldStructure" }),
        ("GameWorldStructure", new[] { "get_Path", "get_StartLocation" }, Array.Empty<string>()),
        ("GameLocation", Array.Empty<string>(), new[] { "UniqueInternalID", "CustomID" }),
        ("LocationMetadata", Array.Empty<string>(), new[] { "LocationUniqueId", "LocationCustomId", "Seed" }),
        ("LocationAddress", Array.Empty<string>(), new[] { "LocationUniqueId", "GatewayIndex" }),
    };

    internal static int Run(string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            stream.Position = 0;
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            var assembly = reader.GetAssemblyDefinition();
            if (reader.GetString(assembly.Name) != "Assembly-CSharp")
            {
                Console.Error.WriteLine("Expected the Assembly-CSharp assembly.");
                return 2;
            }

            Console.WriteLine($"Assembly-CSharp version={assembly.Version} sha256={hash} mvid={reader.GetGuid(reader.GetModuleDefinition().Mvid)}");
            var types = reader.TypeDefinitions.Where(handle => reader.GetString(reader.GetTypeDefinition(handle).Namespace) == "MGSC")
                .ToDictionary(handle => reader.GetString(reader.GetTypeDefinition(handle).Name), StringComparer.Ordinal);
            foreach (var candidate in Candidates)
            {
                if (types.TryGetValue(candidate.Name, out var handle))
                    WriteCandidate(reader, handle, candidate.Methods, candidate.Fields);
                else
                    Console.WriteLine($"MGSC.{candidate.Name}: type missing");
            }

            Console.WriteLine("Metadata candidates only. Event ordering, save identity, and load behavior require installed-game validation.");
            return types.ContainsKey("SaveManager") && types.ContainsKey("RaidMetadata") ? 0 : 3;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            Console.Error.WriteLine($"Unable to read assembly metadata ({error.GetType().Name}).");
            return 2;
        }
    }

    private static void WriteCandidate(MetadataReader reader, TypeDefinitionHandle handle, string[] methods, string[] fields)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = reader.GetString(type.Name);
        var signatures = new Names();
        Console.WriteLine($"MGSC.{name} [0x{MetadataTokens.GetToken(handle):x8}]");

        var observedMethods = new HashSet<string>(StringComparer.Ordinal);
        foreach (var methodHandle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            var methodName = reader.GetString(method.Name);
            if (!methods.Contains(methodName, StringComparer.Ordinal)) continue;
            observedMethods.Add(methodName);
            var signature = method.DecodeSignature(signatures, null);
            var visibility = method.Attributes & MethodAttributes.MemberAccessMask;
            var kind = method.Attributes.HasFlag(MethodAttributes.Static) ? "static" : "instance";
            Console.WriteLine($"  {visibility} {kind} {signature.ReturnType} {methodName}({string.Join(", ", signature.ParameterTypes)}) [0x{MetadataTokens.GetToken(methodHandle):x8}]");
        }
        foreach (var missing in methods.Where(method => !observedMethods.Contains(method)))
            Console.WriteLine($"  method missing: {missing}");

        var observedFields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fieldHandle in type.GetFields())
        {
            var field = reader.GetFieldDefinition(fieldHandle);
            var fieldName = reader.GetString(field.Name);
            if (fields != null && !fields.Contains(fieldName, StringComparer.Ordinal)) continue;
            observedFields.Add(fieldName);
            var visibility = field.Attributes & FieldAttributes.FieldAccessMask;
            var saveAttribute = field.GetCustomAttributes().Any(attribute => IsNativeSaveAttribute(reader, attribute));
            var saveMarker = saveAttribute ? " [MGSC.Save]" : "";
            Console.WriteLine($"  {visibility} field {field.DecodeSignature(signatures, null)} {fieldName}{saveMarker}");
        }
        foreach (var missing in (fields ?? Array.Empty<string>()).Where(field => !observedFields.Contains(field)))
            Console.WriteLine($"  field missing: {missing}");
    }

    private static bool IsNativeSaveAttribute(MetadataReader reader, CustomAttributeHandle handle)
    {
        var constructor = reader.GetCustomAttribute(handle).Constructor;
        EntityHandle attributeType = constructor.Kind switch
        {
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            _ => default
        };
        return Names.Full(reader, attributeType) == "MGSC.Save";
    }
}
