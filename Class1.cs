using Rage;
using Rage.Native;
using LSPD_First_Response.Mod.API;
using LSPD_First_Response.Engine.Scripting.Entities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using System.Drawing;
using System.Reflection;

namespace ResistPlus
{
    public class Settings
    {
        public bool EnablePlugin { get; set; } = true;
        public int ChanceToResist { get; set; } = 50;
        public int ChanceToPullWeapon { get; set; } = 40;
        public bool OnlyPullWeaponIfArmed { get; set; } = true;
        public bool EnableBackupResponse { get; set; } = true;
        public bool EnableArmedResponseUpgrade { get; set; } = true;
        public int BackupResponseDelay { get; set; } = 1500;
        public bool EnableAudioEffects { get; set; } = true;
        public int AudioVolume { get; set; } = 80;
        public bool EnableSuspectDialogue { get; set; } = true;
        public bool EnableOfficerDialogue { get; set; } = true;
        public bool EnableProfanityFilter { get; set; } = true;
        public int DialogueDisplayTime { get; set; } = 3000;
        public bool EnableDebugMode { get; set; } = true;
    }

    public class Main : Plugin
    {
        static Settings settings = new Settings();
        static Random rand = new Random();
        private static readonly object _lockObject = new object(); // New lock object for synchronization

        private static DateTime lastPedCheckTime = DateTime.MinValue;

        static string[] ResistanceAudioFiles;
        static string[] WeaponResistanceAudioFiles;

        static HashSet<uint> processedPeds = new HashSet<uint>();
        static Dictionary<uint, bool> arrestInProgressPeds = new Dictionary<uint, bool>();
        static GameFiber checkFiber;
        static bool pluginEnabled = false;
        static bool isRunning = false;

        private static int totalResistances = 0;
        private static int armedResistances = 0;
        private static int unarmedResistances = 0;
        private static int successfulArrestsAfterResistance = 0;

        public override void Initialize()
        {
            try
            {
                Functions.OnOnDutyStateChanged += OnOnDutyStateChangedHandler;
                AppDomain.CurrentDomain.UnhandledException += UnhandledException;

                if (IsPolicingRedefinedAvailable())
                {
                    HookIntoPREvents();
                    Game.LogTrivial("ResistPlus: Hooked into Policing Redefined events");
                }

                LoadConfig();
                LoadAudioFiles();
                LoadStatistics();
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Failed to initialize plugin: {e.Message}");
            }
        }

        private static void HookIntoPREvents()
        {
            try
            {
                var prAssembly = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name.Contains("PolicingRedefined"));

                if (prAssembly == null)
                {
                    Game.LogTrivial("ResistPlus: PolicingRedefined assembly not found");
                    return;
                }

                var eventsType = prAssembly.GetTypes()
                    .FirstOrDefault(t => t.Name == "Events");

                if (eventsType == null)
                {
                    Game.LogTrivial("ResistPlus: PolicingRedefined Events class not found");
                    return;
                }

                var onPedArrestedEvent = eventsType.GetEvent("OnPedArrested");
                if (onPedArrestedEvent != null)
                {
                    var delegateType = onPedArrestedEvent.EventHandlerType;
                    var methodInfo = typeof(Main).GetMethod("OnPRPedArrestedReflection",
                        BindingFlags.NonPublic | BindingFlags.Static); // Use System.Reflection.BindingFlags

                    var eventDelegate = Delegate.CreateDelegate(delegateType, methodInfo);
                    onPedArrestedEvent.AddEventHandler(null, eventDelegate);

                    Game.LogTrivial("ResistPlus: Successfully hooked into OnPedArrested via reflection");
                }

                var onPedSurrenderedEvent = eventsType.GetEvent("OnPedSurrendered");
                if (onPedSurrenderedEvent != null)
                {
                    var delegateType = onPedSurrenderedEvent.EventHandlerType;
                    var methodInfo = typeof(Main).GetMethod("OnPRPedSurrenderedReflection",
                        BindingFlags.NonPublic | BindingFlags.Static); // Use System.Reflection.BindingFlags

                    var eventDelegate = Delegate.CreateDelegate(delegateType, methodInfo);
                    onPedSurrenderedEvent.AddEventHandler(null, eventDelegate);

                    Game.LogTrivial("ResistPlus: Successfully hooked into OnPedSurrendered via reflection");
                }

                Game.LogTrivial("ResistPlus: Successfully hooked into PR events via reflection");
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Failed to hook into PR events via reflection: {e.Message}");
            }
        }

        private static void OnPRPedArrestedReflection(object pedDelegate, Ped officer, bool freeRoam)
        {
            try
            {
                if (!settings.EnablePlugin) return;

                Ped suspect = ExtractPedFromDelegate(pedDelegate);
                if (suspect == null || !suspect.Exists() || !suspect.IsValid())
                    return;

                lock (_lockObject)
                {
                    if (processedPeds.Contains(suspect.Handle.Value))
                        return;
                }

                bool shouldResist = ShouldResist();

                if (shouldResist)
                {
                    lock (_lockObject)
                    {
                        processedPeds.Add(suspect.Handle.Value);
                    }

                    GameFiber.StartNew(() => HandlePRArrestResistance(suspect, officer));
                }
                else
                {
                    lock (_lockObject)
                    {
                        processedPeds.Add(suspect.Handle.Value);
                    }
                }

                Game.LogTrivial($"ResistPlus: PR arrest event (reflection) - Suspect: {suspect.Handle.Value}, Will resist: {shouldResist}");
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error handling PR arrest event (reflection): {e.Message}");
            }
        }

        private static void HandlePRArrestResistance(Ped suspect, Ped officer)
        {
            try
            {
                if (suspect == null || !suspect.Exists() || !suspect.IsValid())
                    return;

                SafeSleep(200);

                if (Functions.IsPedArrested(suspect) || NativeFunction.Natives.IS_PED_CUFFED<bool>(suspect))
                {
                    Game.LogTrivial("ResistPlus: Suspect already cuffed by PR, skipping resistance");
                    return;
                }

                var result = HandleResistance(suspect);

                if (result.Item1)
                {
                    lock (_lockObject)
                    {
                        totalResistances++;
                        if (result.Item2) armedResistances++; else unarmedResistances++;
                    }

                    DisplayNotification("Suspect is resisting!");
                    if (result.Item2) DisplayNotification("Suspect is pulling a weapon!");

                    if (settings.EnableOfficerDialogue)
                        DisplayOfficerDialogue(result.Item2);

                    if (settings.EnableBackupResponse)
                        GameFiber.StartNew(() => CallForBackup(result.Item2));

                    Game.LogTrivial($"ResistPlus: PR-triggered resistance successful. Total: {totalResistances}");
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error handling PR arrest resistance: {e.Message}");
            }
        }

        private static void OnPRPedSurrenderedReflection(object pedDelegate)
        {
            try
            {
                Ped suspect = ExtractPedFromDelegate(pedDelegate);
                if (suspect?.Exists() == true)
                {
                    lock (_lockObject)
                    {
                        processedPeds.Add(suspect.Handle.Value);
                    }
                    Game.LogTrivial($"ResistPlus: Ped {suspect.Handle.Value} surrendered (reflection) - marked as non-resistant");
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error handling surrender event (reflection): {e.Message}");
            }
        }

        private static Ped ExtractPedFromDelegate(object pedDelegate)
        {
            try
            {
                if (pedDelegate == null) return null;

                var holderProperty = pedDelegate.GetType().GetProperty("Holder");
                if (holderProperty != null)
                {
                    return holderProperty.GetValue(pedDelegate) as Ped;
                }

                Game.LogTrivial("ResistPlus: Could not find Holder property in PedDelegate");
                return null;
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error extracting Ped from delegate: {e.Message}");
                return null;
            }
        }

        private static bool IsPolicingRedefinedAvailable()
        {
            try
            {
                var prAssembly = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name.Contains("PolicingRedefined"));

                if (prAssembly != null)
                {
                    var eventsType = prAssembly.GetTypes()
                        .FirstOrDefault(t => t.Name == "Events");

                    var pedApiType = prAssembly.GetTypes()
                        .FirstOrDefault(t => t.Name == "PedAPI");

                    // Check for BackupAPI class as well
                    var backupApiType = prAssembly.GetTypes()
                        .FirstOrDefault(t => t.Name == "BackupAPI");

                    return eventsType != null && pedApiType != null && backupApiType != null; // All must exist for full compatibility
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static void UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Game.LogTrivial($"ResistPlus CRITICAL ERROR: Unhandled exception: {e.ExceptionObject}");
        }

        private static void DisplayNotification(string message)
        {
            Game.DisplayNotification(message);
        }

        private static void LoadAudioFiles()
        {
            try
            {
                string audioPath = @"Plugins\LSPDFR\ResistPlus\Audio\";

                Directory.CreateDirectory(audioPath + "Resistance");
                Directory.CreateDirectory(audioPath + "WeaponResistance");

                if (Directory.Exists(audioPath + "Resistance"))
                {
                    ResistanceAudioFiles = Directory.GetFiles(audioPath + "Resistance", "*.wav");
                }
                else
                {
                    ResistanceAudioFiles = new string[0];
                }

                if (Directory.Exists(audioPath + "WeaponResistance"))
                {
                    WeaponResistanceAudioFiles = Directory.GetFiles(audioPath + "WeaponResistance", "*.wav");
                }
                else
                {
                    WeaponResistanceAudioFiles = new string[0];
                }

                Game.LogTrivial($"ResistPlus: Loaded {ResistanceAudioFiles.Length} resistance audio files and {WeaponResistanceAudioFiles.Length} weapon resistance audio files.");
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Failed to load audio files: {e.Message}");
                ResistanceAudioFiles = new string[0];
                WeaponResistanceAudioFiles = new string[0];
            }
        }

        public override void Finally()
        {
            try
            {
                lock (_lockObject)
                {
                    isRunning = false;
                }

                if (checkFiber != null && checkFiber.IsAlive)
                {
                    SafeSleep(100);

                    lock (_lockObject)
                    {
                        if (checkFiber != null && checkFiber.IsAlive)
                            checkFiber.Abort();
                    }
                }

                Functions.OnOnDutyStateChanged -= OnOnDutyStateChangedHandler;
                SaveStatistics();
                Game.LogTrivial("ResistPlus: Plugin unloaded.");
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error during cleanup: {e.Message}");
            }
        }

        private static void OnOnDutyStateChangedHandler(bool onDuty)
        {
            try
            {
                if (onDuty)
                {
                    lock (_lockObject)
                    {
                        if (checkFiber != null && checkFiber.IsAlive)
                        {
                            pluginEnabled = false;
                            SafeSleep(100);
                            if (checkFiber != null && checkFiber.IsAlive)
                                checkFiber.Abort();
                        }

                        pluginEnabled = true;
                    }
                    checkFiber = GameFiber.StartNew(ProcessLoop);
                    Game.LogTrivial("ResistPlus: Started monitoring arrests.");
                    Game.DisplayNotification("~b~ResistPlus~w~ has been ~g~loaded~w~. Enjoy!");
                }
                else
                {
                    lock (_lockObject)
                    {
                        pluginEnabled = false;
                    }

                    if (checkFiber != null && checkFiber.IsAlive)
                    {
                        SafeSleep(100);
                        lock (_lockObject)
                        {
                            if (checkFiber != null && checkFiber.IsAlive)
                                checkFiber.Abort();
                        }
                    }
                    Game.LogTrivial("ResistPlus: Stopped monitoring arrests.");
                    SaveStatistics();
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error in OnOnDutyStateChanged: {e.Message}");
            }
        }

        private static void SafeSleep(int ms)
        {
            try
            {
                GameFiber.Sleep(ms);
            }
            catch (ThreadAbortException)
            {
                throw;
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error during sleep: {e.Message}");
            }
        }

        // IsArrestBeingAttempted method (from previous turn, this one is correct for strict detection)
        static bool IsArrestBeingAttempted(Ped suspect, Ped player)
        {
            if (suspect == null || !suspect.Exists() || !suspect.IsValid() ||
                player == null || !player.Exists() || !player.IsValid())
                return false;

            try
            {
                // NEW: Prioritize Policing Redefined's detection and filters if available
                if (IsPolicingRedefinedAvailable())
                {
                    try
                    {
                        var prAssembly = AppDomain.CurrentDomain.GetAssemblies()
                            .FirstOrDefault(a => a.GetName().Name.Contains("PolicingRedefined"));
                        var pedApiType = prAssembly?.GetTypes().FirstOrDefault(t => t.Name == "PedAPI");

                        // Check if this is a PR backup ped (we don't want backup to resist)
                        var isPedBackupPedMethod = pedApiType?.GetMethod("IsPedBackupPed", BindingFlags.Public | BindingFlags.Static);
                        if (isPedBackupPedMethod != null)
                        {
                            bool isBackupPed = (bool)isPedBackupPedMethod.Invoke(null, new object[] { suspect });
                            if (isBackupPed)
                            {
                                if (settings.EnableDebugMode)
                                    Game.LogTrivial($"ResistPlus DEBUG: Ped {suspect.Handle.Value} is a PR backup ped, skipping resistance check.");
                                return false; // Don't make backup peds resist
                            }
                        }

                        // Use reflection to call PolicingRedefined.PedAPI.IsPedArrested(suspect)
                        var isPedArrestedMethod = pedApiType?.GetMethod("IsPedArrested", BindingFlags.Public | BindingFlags.Static);
                        if (isPedArrestedMethod != null)
                        {
                            bool prIsArrested = (bool)isPedArrestedMethod.Invoke(null, new object[] { suspect });
                            if (prIsArrested)
                            {
                                if (settings.EnableDebugMode)
                                    Game.LogTrivial($"ResistPlus DEBUG: Arrest detected via PR.PedAPI.IsPedArrested for {suspect.Handle.Value}");
                                return true;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (settings.EnableDebugMode)
                            Game.LogTrivial($"ResistPlus DEBUG: Error in PR-specific detection for {suspect.Handle.Value}: {ex.Message}");
                        // Fallback to vanilla detection if PR call fails
                    }
                }

                // --- Existing vanilla LSPDFR detection logic (fallback if PR not available or PR check fails) ---
                if (!suspect.Exists() || !suspect.IsValid()) return false;
                if (Functions.IsPedArrested(suspect)) return false;

                if (!suspect.Exists() || !suspect.IsValid()) return false;
                if (NativeFunction.Natives.IS_PED_CUFFED<bool>(suspect)) return false;

                if (!suspect.Exists() || !suspect.IsValid()) return false;
                if (NativeFunction.Natives.GET_PED_CONFIG_FLAG<bool>(suspect, 120) ||
                    NativeFunction.Natives.GET_PED_CONFIG_FLAG<bool>(suspect, 122))
                    return false;

                if (!suspect.Exists() || !suspect.IsValid() || !player.Exists() || !player.IsValid()) return false;
                int relationship = NativeFunction.Natives.GET_RELATIONSHIP_BETWEEN_PEDS<int>(suspect, player);
                if (relationship == 1 || relationship == 2)
                    return false;

                if (!suspect.Exists() || !suspect.IsValid() || !player.Exists() || !player.IsValid()) return false;
                float distance = suspect.DistanceTo(player);
                if (distance > 3.0f) return false;

                bool playerArresting = false;
                bool suspectBeingArrested = false;
                bool playerNearAndInteracting = false;

                try
                {
                    playerArresting = NativeFunction.Natives.IS_PED_CUFFING<bool>(player) ||
                                     NativeFunction.Natives.GET_IS_TASK_ACTIVE<bool>(player, 307) ||
                                     NativeFunction.Natives.GET_IS_TASK_ACTIVE<bool>(player, 308) ||
                                     (player.IsAiming && player.Inventory.EquippedWeapon != null &&
                                      player.Inventory.EquippedWeapon.Hash == WeaponHash.StunGun);
                }
                catch { playerArresting = false; }

                try
                {
                    suspectBeingArrested = NativeFunction.Natives.IS_PED_BEING_ARRESTED<bool>(suspect) ||
                                          NativeFunction.Natives.GET_IS_TASK_ACTIVE<bool>(suspect, 318) ||
                                          NativeFunction.Natives.GET_IS_TASK_ACTIVE<bool>(suspect, 319) ||
                                          NativeFunction.Natives.IS_PED_PLAYING_ANIM<bool>(suspect, "mp_arresting", "idle", 3) ||
                                          NativeFunction.Natives.IS_PED_PLAYING_ANIM<bool>(suspect, "mp_arrest_paired", "crook_p2_back_right", 3) ||
                                          NativeFunction.Natives.IS_PED_PLAYING_ANIM<bool>(suspect, "random@arrests", "idle_2_hands_up", 3);
                }
                catch { suspectBeingArrested = false; }

                try
                {
                    playerNearAndInteracting = distance < 2.5f &&
                                             (Game.IsKeyDown(Keys.E) ||
                                              Game.IsControlPressed(0, GameControl.Context) ||
                                              Game.IsControlPressed(0, GameControl.Arrest));
                }
                catch { playerNearAndInteracting = false; }

                return playerArresting || suspectBeingArrested || playerNearAndInteracting;
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error in arrest detection: {e.Message}");
                return false;
            }
        }

        static void ProcessLoop()
        {
            lock (_lockObject)
            {
                isRunning = true;
            }
            int pedCheckIntervalMs = 250; // Default for vanilla mode

            while (true)
            {
                lock (_lockObject)
                {
                    if (!pluginEnabled)
                    {
                        Game.LogTrivial("ResistPlus: Process loop stopping due to plugin being disabled.");
                        break;
                    }
                }

                try
                {
                    GameFiber.Yield();

                    // Check if PR is available and adjust behavior
                    bool prAvailable = IsPolicingRedefinedAvailable();
                    if (prAvailable)
                    {

                        pedCheckIntervalMs = 1000; // Slower check interval when PR events are active

                        if (Game.LocalPlayer?.Character?.Exists() != true)
                        {
                            SafeSleep(500);
                            continue;
                        }

                        // Just do cleanup and very light checks, as PR events handle the core resistance logic
                        if (Game.GameTime % 30000 < 100) // Run cleanup every 30 seconds
                        {
                            CleanupOldPeds();
                        }
                        SafeSleep(pedCheckIntervalMs);
                        continue; // Skip the vanilla detection logic below if PR is active
                    }
                    else
                    {
                        pedCheckIntervalMs = 250; // Restore faster check interval for vanilla mode

                        if (Game.LocalPlayer == null || Game.LocalPlayer.Character == null || !Game.LocalPlayer.Character.Exists())
                        {
                            SafeSleep(500);
                            continue;
                        }

                        if ((DateTime.Now - lastPedCheckTime).TotalMilliseconds < pedCheckIntervalMs)
                        {
                            SafeSleep(100);
                            continue;
                        }
                        lastPedCheckTime = DateTime.Now;

                        Ped player = Game.LocalPlayer.Character;
                        if (player == null || !player.Exists() || !player.IsValid())
                        {
                            SafeSleep(500);
                            continue;
                        }

                        List<Ped> allPeds;
                        try
                        {
                            allPeds = World.GetAllPeds()
                                .Where(p => p != null && p.Exists() && p.IsValid())
                                .ToList();
                        }
                        catch (Exception)
                        {
                            SafeSleep(pedCheckIntervalMs);
                            continue;
                        }

                        foreach (Ped ped in allPeds)
                        {
                            try
                            {
                                if (ped == null || !ped.Exists() || !ped.IsValid() || !ped.IsAlive || ped == player)
                                    continue;

                                float distance;
                                try
                                {
                                    if (!ped.Exists() || !ped.IsValid() || !player.Exists() || !player.IsValid())
                                        continue;
                                    distance = ped.DistanceTo(player);
                                }
                                catch (Exception)
                                {
                                    continue;
                                }

                                if (distance > 10f)
                                {
                                    lock (_lockObject)
                                    {
                                        if (arrestInProgressPeds.ContainsKey(ped.Handle.Value))
                                        {
                                            arrestInProgressPeds.Remove(ped.Handle.Value);
                                        }
                                    }
                                    continue;
                                }

                                bool isInArrestState = false;
                                try
                                {
                                    if (!ped.Exists() || !ped.IsValid()) continue;
                                    isInArrestState = NativeFunction.Natives.IS_PED_PLAYING_ANIM<bool>(ped, "mp_arresting", "idle", 3) ||
                                                      NativeFunction.Natives.IS_PED_PLAYING_ANIM<bool>(ped, "mp_arrest_paired", "crook_p2_back_right", 3) ||
                                                      NativeFunction.Natives.GET_PED_CONFIG_FLAG<bool>(ped, 120);
                                }
                                catch (Exception)
                                {
                                    continue;
                                }

                                if (isInArrestState)
                                {
                                    lock (_lockObject)
                                    {
                                        if (arrestInProgressPeds.ContainsKey(ped.Handle.Value))
                                            arrestInProgressPeds.Remove(ped.Handle.Value);
                                    }
                                    continue;
                                }

                                lock (_lockObject)
                                {
                                    if (processedPeds.Contains(ped.Handle.Value))
                                        continue;
                                }

                                bool isCuffed = false;
                                try
                                {
                                    isCuffed = Functions.IsPedArrested(ped) || NativeFunction.Natives.IS_PED_CUFFED<bool>(ped);
                                }
                                catch (Exception)
                                {
                                    isCuffed = false;
                                }

                                if (isCuffed)
                                    continue;

                                bool isBeingArrested = false;
                                try
                                {
                                    isBeingArrested = IsArrestBeingAttempted(ped, player);
                                }
                                catch (Exception)
                                {
                                    isBeingArrested = false;
                                }

                                if (isBeingArrested)
                                {
                                    lock (_lockObject)
                                    {
                                        if (!arrestInProgressPeds.ContainsKey(ped.Handle.Value))
                                        {
                                            arrestInProgressPeds[ped.Handle.Value] = true;
                                            GameFiber.StartNew(() => AttemptResistanceWithRetry(ped));
                                        }
                                    }
                                }
                            }
                            catch (Exception e)
                            {
                                Game.LogTrivial($"ResistPlus ERROR: Error processing ped: {e.Message}");
                                continue;
                            }
                        }

                        try
                        {
                            CleanupOldPeds();
                        }
                        catch (Exception e)
                        {
                            Game.LogTrivial($"ResistPlus ERROR: Error cleaning up peds: {e.Message}");
                        }
                    } // End of vanilla LSPDFR detection logic (else block for prAvailable)
                }
                catch (ThreadAbortException)
                {
                    Game.LogTrivial("ResistPlus: Process loop terminated gracefully.");
                    return;
                }
                catch (Exception e)
                {
                    Game.LogTrivial($"ResistPlus ERROR: Critical error in main loop: {e.Message}");
                    Game.LogTrivial($"Stack Trace: {e.StackTrace}");
                    SafeSleep(5000);
                }
            } // End of while(true)
        } // End of ProcessLoop method

        static bool ShouldResist()
        {
            try
            {
                int resistRoll;
                lock (_lockObject)
                {
                    resistRoll = rand.Next(100);
                }
                return resistRoll < settings.ChanceToResist;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static Tuple<bool, bool> HandleResistance(Ped suspect)
        {
            if (suspect == null || !suspect.Exists() || !suspect.IsValid())
                return Tuple.Create(false, false);

            bool willPullWeapon = false;
            bool isArmed = false;

            try
            {
                if (!suspect.Exists() || !suspect.IsValid())
                    return Tuple.Create(false, false);

                if (Functions.IsPedArrested(suspect) || NativeFunction.Natives.IS_PED_CUFFED<bool>(suspect))
                {
                    Game.LogTrivial("ResistPlus: Suspect already cuffed by another system, skipping resistance attempt.");
                    return Tuple.Create(false, false);
                }

                try
                {
                    suspect.Tasks.Clear();
                    NativeFunction.Natives.CLEAR_PED_TASKS_IMMEDIATELY(suspect);
                }
                catch { /* Continue if this fails */ }

                try
                {
                    NativeFunction.Natives.SET_PED_CONFIG_FLAG(suspect, 120, false);
                }
                catch { /* Continue if this fails */ }

                try
                {
                    if (Functions.IsPedArrested(suspect))
                        Functions.SetPedAsArrested(suspect, false);
                }
                catch { /* Continue if this fails */ }

                SafeSleep(50);

                if (suspect.IsRagdoll || suspect.IsGettingUp)
                {
                    NativeFunction.Natives.SET_PED_TO_RAGDOLL_WITH_FALL(suspect, 1, 1, 0, 0, 0, 0, 0);
                    SafeSleep(100);
                    NativeFunction.Natives.SET_PED_TO_RAGDOLL_WITH_FALL(suspect, 1, 1, 0, 0, 0, 0, 0);
                    SafeSleep(200);
                    NativeFunction.Natives.TASK_STAND_STILL(suspect, -1);
                    SafeSleep(100);
                }

                int weaponRoll;
                lock (_lockObject)
                {
                    weaponRoll = rand.Next(100);
                }
                willPullWeapon = weaponRoll < settings.ChanceToPullWeapon;

                try { isArmed = suspect.Inventory.Weapons.Count > 0; } catch { isArmed = false; }

                if (willPullWeapon && (!settings.OnlyPullWeaponIfArmed || isArmed))
                {
                    if (isArmed)
                    {
                        try
                        {
                            WeaponDescriptor weapon = suspect.Inventory.Weapons.First();
                            suspect.Inventory.EquippedWeapon = weapon;
                        }
                        catch { /* Continue if weapon equipping fails */ }

                        try
                        {
                            NativeFunction.Natives.SET_PED_COMBAT_ATTRIBUTES(suspect, 46, true);
                            NativeFunction.Natives.SET_PED_COMBAT_ATTRIBUTES(suspect, 5, true);
                        }
                        catch { /* Continue if setting combat attributes fails */ }
                    }

                    if (settings.EnableAudioEffects)
                    {
                        PlayResistanceAudio(true);
                    }

                    SafeSleep(300);

                    lock (_lockObject)
                    {
                        if (!pluginEnabled)
                            return Tuple.Create(false, false);
                    }


                    try { suspect.Tasks.FightAgainst(Game.LocalPlayer.Character, -1); } catch { /* Continue if fight task fails */ }
                }
                else
                {
                    if (settings.EnableAudioEffects)
                    {
                        PlayResistanceAudio(false);
                    }

                    SafeSleep(300);

                    lock (_lockObject)
                    {
                        if (!pluginEnabled)
                            return Tuple.Create(false, false);
                    }

                    try
                    {
                        NativeFunction.Natives.SET_PED_COMBAT_ATTRIBUTES(suspect, 0, false);
                        NativeFunction.Natives.SET_PED_COMBAT_ATTRIBUTES(suspect, 5, true);
                    }
                    catch { /* Continue if setting combat attributes fails */ }

                    try { suspect.Tasks.FightAgainst(Game.LocalPlayer.Character, -1); } catch { /* Continue if fight task fails */ }
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error handling resistance: {e.Message}");
                return Tuple.Create(false, false);
            }
            return Tuple.Create(true, willPullWeapon && isArmed);
        }

        static void AttemptResistanceWithRetry(Ped suspect)
        {
            int[] delays = { 100, 500, 1000, 1500 };

            foreach (int delay in delays)
            {
                SafeSleep(delay);

                lock (_lockObject)
                {
                    if (!pluginEnabled || suspect == null || !suspect.Exists() || !suspect.IsValid()) return;
                }

                if (suspect != null && suspect.Exists() && suspect.IsValid() &&
                    IsArrestBeingAttempted(suspect, Game.LocalPlayer.Character) &&
                    !Functions.IsPedArrested(suspect) &&
                    !NativeFunction.Natives.IS_PED_CUFFED<bool>(suspect))
                {
                    bool shouldResist = ShouldResist();
                    uint pedHandle = suspect.Handle.Value;

                    lock (_lockObject)
                    {
                        if (shouldResist && !processedPeds.Contains(pedHandle))
                        {
                            var result = HandleResistance(suspect);
                            if (result.Item1)
                            {
                                processedPeds.Add(pedHandle);
                                totalResistances++;
                                if (result.Item2) armedResistances++; else unarmedResistances++;

                                DisplayNotification("Suspect is resisting!");
                                if (result.Item2) DisplayNotification("Suspect is pulling a weapon!");

                                if (settings.EnableOfficerDialogue)
                                    DisplayOfficerDialogue(result.Item2);

                                if (settings.EnableBackupResponse)
                                    GameFiber.StartNew(() => CallForBackup(result.Item2));

                                Game.LogTrivial($"ResistPlus: Resistance successfully initiated. Total resistances: {totalResistances}");
                                return;
                            }
                        }
                        else if (!shouldResist)
                        {
                            processedPeds.Add(pedHandle);
                            return;
                        }
                    }
                }
            }
        }

        private static void DisplayOfficerDialogue(bool isArmedThreat)
        {
            if (!settings.EnableOfficerDialogue) return;

            if (Game.LocalPlayer?.Character == null || !Game.LocalPlayer.Character.Exists() || !Game.LocalPlayer.Character.IsValid())
                return;

            string[] dialogueOptions;
            string officerName = Functions.GetPersonaForPed(Game.LocalPlayer.Character).FullName;

            if (isArmedThreat)
            {
                dialogueOptions = new string[]
                {
                    $"~g~Officer {officerName}:~w~ Suspect is armed! Get down!",
                    $"~g~Officer {officerName}:~w~ Weapon drawn! Engage!",
                    $"~g~Officer {officerName}:~w~ Drop the weapon now!",
                    $"~g~Officer {officerName}:~w~ Shots fired! I repeat, shots fired!"
                };
            }
            else
            {
                dialogueOptions = new string[]
                {
                    $"~g~Officer {officerName}:~w~ Stop resisting! Get on the ground!",
                    $"~g~Officer {officerName}:~w~ Don't make this harder than it has to be!",
                    $"~g~Officer {officerName}:~w~ You are under arrest! Comply!",
                    $"~g~Officer {officerName}:~w~ Stop fighting me!"
                };
            }

            lock (_lockObject)
            {
                string dialogue = dialogueOptions[rand.Next(dialogueOptions.Length)];
                Game.DisplaySubtitle(dialogue, settings.DialogueDisplayTime);
                Game.LogTrivial($"ResistPlus: Officer Dialogue: {dialogue}");
            }
        }

        static void CallForBackup(bool isArmedThreat)
        {
            try
            {
                SafeSleep(settings.BackupResponseDelay);

                lock (_lockObject)
                {
                    if (!pluginEnabled) return;
                }

                bool prBackupCalled = false;

                if (IsPolicingRedefinedAvailable())
                {
                    try
                    {
                        var prAssembly = AppDomain.CurrentDomain.GetAssemblies()
                            .FirstOrDefault(a => a.GetName().Name.Contains("PolicingRedefined"));
                        var backupApiType = prAssembly?.GetTypes().FirstOrDefault(t => t.Name == "BackupAPI");

                        if (backupApiType != null)
                        {
                            // Find the RequestBackup method at player position
                            var requestBackupMethod = backupApiType.GetMethod("RequestBackup",
                                BindingFlags.Public | BindingFlags.Static,
                                null,
                                new Type[] { typeof(object), typeof(object), typeof(bool) },
                                null);

                            if (requestBackupMethod != null)
                            {
                                // Get the EBackupUnit enum type from PR's assembly
                                var eBackupUnitType = prAssembly.GetType("PolicingRedefined.EBackupUnit");
                                var eBackupResponseCodeType = prAssembly.GetType("PolicingRedefined.BackupResponseCode");

                                if (eBackupUnitType != null && eBackupResponseCodeType != null)
                                {
                                    // Convert LSPD_First_Response.EBackupUnitType to PR's EBackupUnit
                                    // We'll hardcode to LocalPatrol for simplicity, as ResistPlus only calls for local units
                                    object prBackupUnit = Enum.Parse(eBackupUnitType, "LocalPatrol");

                                    // Convert LSPD_First_Response.EBackupResponseType to PR's BackupResponseCode
                                    object prResponseCode = isArmedThreat && settings.EnableArmedResponseUpgrade ?
                                        Enum.Parse(eBackupResponseCodeType, "Code3") :
                                        Enum.Parse(eBackupResponseCodeType, "Code2");

                                    // Invoke PR's RequestBackup method
                                    prBackupCalled = (bool)requestBackupMethod.Invoke(null,
                                        new object[] { prBackupUnit, prResponseCode, true }); // dispatchNotification = true

                                    if (prBackupCalled)
                                    {
                                        Game.LogTrivial($"ResistPlus: Called backup via PR.BackupAPI.RequestBackup - Unit: {prBackupUnit}, Code: {prResponseCode}");
                                        if (isArmedThreat && settings.EnableArmedResponseUpgrade)
                                        {
                                            Game.DisplayNotification("~b~Dispatch (PR): ~w~All units, officer needs assistance with ~r~armed suspect~w~. Code 3.");
                                        }
                                        else
                                        {
                                            Game.DisplayNotification("~b~Dispatch (PR): ~w~Officer requesting backup for resisting suspect. Code 2.");
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Game.LogTrivial($"ResistPlus ERROR: Failed to call PR backup via reflection: {ex.Message}");
                        prBackupCalled = false; // Ensure fallback if reflection fails
                    }
                }

                // --- Fallback to vanilla LSPDFR backup if PR backup was not called ---
                if (!prBackupCalled)
                {
                    LSPD_First_Response.EBackupResponseType responseType;

                    if (isArmedThreat && settings.EnableArmedResponseUpgrade)
                    {
                        responseType = LSPD_First_Response.EBackupResponseType.Code3;
                        PlayRadioCallAudio(true);
                        Game.DisplayNotification("~b~Dispatch: ~w~All units, officer needs assistance with ~r~armed suspect~w~. Code 3.");
                    }
                    else
                    {
                        responseType = LSPD_First_Response.EBackupResponseType.Code2;
                        PlayRadioCallAudio(false);
                        Game.DisplayNotification("~b~Dispatch: ~w~Officer requesting backup for resisting suspect. Code 2.");
                    }

                    Functions.RequestBackup(Game.LocalPlayer.Character.Position, responseType, LSPD_First_Response.EBackupUnitType.LocalUnit);
                    Game.LogTrivial($"ResistPlus: Called for backup (Vanilla LSPDFR) - Response type: {responseType}");
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error calling for backup: {e.Message}");
            }
        }

        static void PlayResistanceAudio(bool isArmedResistance)
        {
            try
            {
                if (!settings.EnableAudioEffects) return;

                string[] audioFiles = isArmedResistance ? WeaponResistanceAudioFiles : ResistanceAudioFiles;

                if (audioFiles.Length == 0)
                {
                    Game.LogTrivial($"ResistPlus: No {(isArmedResistance ? "weapon resistance" : "standard resistance")} audio files available");
                    return;
                }

                string audioFile;
                lock (_lockObject)
                {
                    audioFile = audioFiles[rand.Next(audioFiles.Length)];
                }

                try
                {
                    float volume = settings.AudioVolume / 100f;
                    string fileName = Path.GetFileName(audioFile);
                    NativeFunction.Natives.PLAY_SOUND_FROM_ENTITY(-1, fileName, Game.LocalPlayer.Character, "ResistPlus_CustomAudio", true, 0);

                    Game.LogTrivial($"ResistPlus: Playing resistance audio: {fileName} (Volume: {volume})");
                }
                catch (Exception e)
                {
                    Game.LogTrivial($"ResistPlus ERROR: Failed to play custom resistance audio: {e.Message}");
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error playing resistance audio: {e.Message}");
            }
        }

        static void PlayRadioCallAudio(bool isArmedThreat)
        {
            try
            {
                if (!settings.EnableAudioEffects) return;

                float volume = settings.AudioVolume / 100f;
                uint soundId;

                lock (_lockObject)
                {
                    soundId = NativeFunction.Natives.GET_SOUND_ID<uint>();
                }

                if (soundId != 0)
                {
                    string soundName = isArmedThreat ? "POLICE_CALL_FOR_BACKUP" : "POLICE_REPORT_RESPONSE_CODE_02";
                    string soundSet = "POLICE_RADIO_SFX";

                    NativeFunction.Natives.PLAY_SOUND_FRONTEND(soundId, soundName, soundSet, false);
                    NativeFunction.Natives.SET_VARIABLE_ON_SOUND(soundId, "Volume", volume);

                    Game.LogTrivial($"ResistPlus: Playing built-in radio sound: {soundName} (Volume: {volume})");
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Failed to play built-in radio audio: {e.Message}");
            }
        }

        static void CleanupOldPeds()
        {
            if (Game.GameTime % 30000 < 100)
            {
                if (Game.LocalPlayer?.Character == null || !Game.LocalPlayer.Character.Exists() || !Game.LocalPlayer.Character.IsValid())
                    return;

                Ped player = Game.LocalPlayer.Character;
                List<uint> toRemove = new List<uint>();

                lock (_lockObject)
                {
                    foreach (uint handle in processedPeds)
                    {
                        try
                        {
                            bool pedExists = false;
                            foreach (Ped worldPed in World.GetAllPeds().Where(p => p != null && p.Exists() && p.IsValid()))
                            {
                                if (worldPed.Handle.Value == handle)
                                {
                                    pedExists = true;
                                    try
                                    {
                                        if (!worldPed.IsAlive || worldPed.DistanceTo(player) > 100f)
                                        {
                                            toRemove.Add(handle);
                                        }
                                    }
                                    catch
                                    {
                                        toRemove.Add(handle);
                                    }
                                    break;
                                }
                            }

                            if (!pedExists)
                            {
                                toRemove.Add(handle);
                            }
                        }
                        catch
                        {
                            toRemove.Add(handle);
                        }
                    }

                    foreach (uint handle in toRemove)
                    {
                        try
                        {
                            processedPeds.Remove(handle);
                        }
                        catch { /* Ignore if removal fails */ }
                    }
                }
            }
        }

        private static string GetStatsPath()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", "LSPDFR", "ResistPlus_Stats.ini");
        }

        private static void LoadStatistics()
        {
            try
            {
                string path = GetStatsPath();
                if (File.Exists(path))
                {
                    SimpleIni ini = new SimpleIni(path);
                    lock (_lockObject)
                    {
                        totalResistances = int.Parse(ini.ReadString("Statistics", "TotalResistances", totalResistances.ToString()));
                        armedResistances = int.Parse(ini.ReadString("Statistics", "ArmedResistances", armedResistances.ToString()));
                        unarmedResistances = int.Parse(ini.ReadString("Statistics", "UnarmedResistances", unarmedResistances.ToString()));
                        successfulArrestsAfterResistance = int.Parse(ini.ReadString("Statistics", "SuccessfulArrestsAfterResistance", successfulArrestsAfterResistance.ToString()));
                    }
                    Game.LogTrivial($"ResistPlus: Stats loaded. Total: {totalResistances}, Armed: {armedResistances}, Unarmed: {unarmedResistances}, Arrests: {successfulArrestsAfterResistance}");
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Failed to load statistics: {e.Message}");
            }
        }

        private static void SaveStatistics()
        {
            try
            {
                string path = GetStatsPath();
                SimpleIni ini = new SimpleIni(path);

                lock (_lockObject)
                {
                    ini.Write("Statistics", "TotalResistances", totalResistances.ToString());
                    ini.Write("Statistics", "ArmedResistances", armedResistances.ToString());
                    ini.Write("Statistics", "UnarmedResistances", unarmedResistances.ToString());
                    ini.Write("Statistics", "SuccessfulArrestsAfterResistance", successfulArrestsAfterResistance.ToString());
                }
                ini.Save();
                Game.LogTrivial($"ResistPlus: Stats saved. Total: {totalResistances}, Armed: {armedResistances}, Unarmed: {unarmedResistances}, Arrests: {successfulArrestsAfterResistance}");
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Failed to save statistics: {e.Message}");
            }
        }

        static void LoadConfig()
        {
            try
            {
                string iniPath = @"Plugins\LSPDFR\ResistPlus.ini";
                if (!File.Exists(iniPath))
                {
                    Game.LogTrivial("ResistPlus: INI not found, creating default config.");
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(iniPath));
                        using (StreamWriter writer = new StreamWriter(iniPath))
                        {
                            writer.WriteLine("[ResistPlus]");
                            writer.WriteLine("# Enable the plugin (true/false)");
                            writer.WriteLine("EnablePlugin = true");
                            writer.WriteLine("");
                            writer.WriteLine("# % chance a suspect will resist arrest (0 to 100)");
                            writer.WriteLine("ChanceToResist = 50");
                            writer.WriteLine("");
                            writer.WriteLine("# % chance they will pull a weapon instead of just fighting (if armed)");
                            writer.WriteLine("ChanceToPullWeapon = 40");
                            writer.WriteLine("");
                            writer.WriteLine("# Only allow weapon resistance if suspect is already armed (true/false)");
                            writer.WriteLine("OnlyPullWeaponIfArmed = true");
                            writer.WriteLine("");

                            writer.WriteLine("[BackupResponse]");
                            writer.WriteLine("# Enable automatic backup calls when suspects resist (true/false)");
                            writer.WriteLine("EnableBackupResponse = true");
                            writer.WriteLine("");
                            writer.WriteLine("# Upgrade to Code 3 response for armed suspects (true/false)");
                            writer.WriteLine("EnableArmedResponseUpgrade = true");
                            writer.WriteLine("");
                            writer.WriteLine("# Delay in milliseconds before backup is called");
                            writer.WriteLine("BackupResponseDelay = 1500");
                            writer.WriteLine("");

                            writer.WriteLine("[Audio]");
                            writer.WriteLine("# Enable audio effects for resistance and radio calls (true/false)");
                            writer.WriteLine("EnableAudioEffects = true");
                            writer.WriteLine("");
                            writer.WriteLine("# Enable suspect dialogue during resistance (true/false)");
                            writer.WriteLine("EnableSuspectDialogue = true"); // For v1.2
                            writer.WriteLine("");
                            writer.WriteLine("# Audio volume (0-100)");
                            writer.WriteLine("AudioVolume = 80");

                            writer.WriteLine("");
                            writer.WriteLine("[Dialogue]");
                            writer.WriteLine("# Enable officer dialogue subtitles during resistance (true/false)");
                            writer.WriteLine("EnableOfficerDialogue = true");
                            writer.WriteLine("");
                            writer.WriteLine("# Enable profanity filter for dialogue (true/false)");
                            writer.WriteLine("EnableProfanityFilter = true");
                            writer.WriteLine("");
                            writer.WriteLine("# Time in milliseconds for dialogue subtitles to stay on screen");
                            writer.WriteLine("DialogueDisplayTime = 3000");
                        }
                    }
                    catch (Exception e)
                    {
                        Game.LogTrivial($"ResistPlus ERROR: Failed to create default config: {e.Message}");
                    }
                    return;
                }

                var ini = new SimpleIni(iniPath);

                settings.EnablePlugin = bool.Parse(ini.ReadString("ResistPlus", "EnablePlugin", settings.EnablePlugin.ToString()));
                settings.ChanceToResist = int.Parse(ini.ReadString("ResistPlus", "ChanceToResist", settings.ChanceToResist.ToString()));
                settings.ChanceToPullWeapon = int.Parse(ini.ReadString("ResistPlus", "ChanceToPullWeapon", settings.ChanceToPullWeapon.ToString()));
                settings.OnlyPullWeaponIfArmed = bool.Parse(ini.ReadString("ResistPlus", "OnlyPullWeaponIfArmed", settings.OnlyPullWeaponIfArmed.ToString()));

                settings.EnableBackupResponse = bool.Parse(ini.ReadString("BackupResponse", "EnableBackupResponse", settings.EnableBackupResponse.ToString()));
                settings.EnableArmedResponseUpgrade = bool.Parse(ini.ReadString("BackupResponse", "EnableArmedResponseUpgrade", settings.EnableArmedResponseUpgrade.ToString()));
                settings.BackupResponseDelay = int.Parse(ini.ReadString("BackupResponse", "BackupResponseDelay", settings.BackupResponseDelay.ToString()));

                settings.EnableAudioEffects = bool.Parse(ini.ReadString("Audio", "EnableAudioEffects", settings.EnableAudioEffects.ToString()));
                settings.EnableSuspectDialogue = bool.Parse(ini.ReadString("Audio", "EnableSuspectDialogue", settings.EnableSuspectDialogue.ToString()));
                settings.AudioVolume = int.Parse(ini.ReadString("Audio", "AudioVolume", settings.AudioVolume.ToString()));

                settings.EnableOfficerDialogue = bool.Parse(ini.ReadString("Dialogue", "EnableOfficerDialogue", settings.EnableOfficerDialogue.ToString()));
                settings.EnableProfanityFilter = bool.Parse(ini.ReadString("Dialogue", "EnableProfanityFilter", settings.EnableProfanityFilter.ToString()));
                settings.DialogueDisplayTime = int.Parse(ini.ReadString("Dialogue", "DialogueDisplayTime", settings.DialogueDisplayTime.ToString()));

                settings.ChanceToResist = Math.Max(0, Math.Min(100, settings.ChanceToResist));
                settings.ChanceToPullWeapon = Math.Max(0, Math.Min(100, settings.ChanceToPullWeapon));
                settings.BackupResponseDelay = Math.Max(0, Math.Min(10000, settings.BackupResponseDelay));
                settings.AudioVolume = Math.Max(0, Math.Min(100, settings.AudioVolume));
                settings.DialogueDisplayTime = Math.Max(1000, Math.Min(10000, settings.DialogueDisplayTime));

                Game.LogTrivial($"ResistPlus: Config loaded. Resist: {settings.ChanceToResist}%, Weapon: {settings.ChanceToPullWeapon}%, OnlyArmed: {settings.OnlyPullWeaponIfArmed}");
                Game.LogTrivial($"ResistPlus: Backup Response - Enabled: {settings.EnableBackupResponse}, Armed Upgrade: {settings.EnableArmedResponseUpgrade}, Delay: {settings.BackupResponseDelay}ms");
                Game.LogTrivial($"ResistPlus: Audio - Effects: {settings.EnableAudioEffects}, Suspect Dialogue: {settings.EnableSuspectDialogue}, Officer Dialogue: {settings.EnableOfficerDialogue}, Volume: {settings.AudioVolume}%, Profanity Filter: {settings.EnableProfanityFilter}, Dialogue Time: {settings.DialogueDisplayTime}ms");
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Failed to load config: {e.Message}");
                Game.LogTrivial("ResistPlus: Using default values.");
                settings = new Settings();
            }
        }
    }

    public class SimpleIni
    {
        private readonly Dictionary<string, Dictionary<string, string>> data = new Dictionary<string, Dictionary<string, string>>();
        private string _filePath;
        private bool _isDirty = false;

        public SimpleIni(string path)
        {
            _filePath = path;
            try
            {
                string currentSection = "";
                foreach (var line in File.ReadLines(path))
                {
                    try
                    {
                        var trimmed = line.Trim();
                        if (trimmed.StartsWith(";") || trimmed == "")
                            continue;
                        if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                        {
                            currentSection = trimmed.Substring(1, trimmed.Length - 2);
                            if (!data.ContainsKey(currentSection))
                                data[currentSection] = new Dictionary<string, string>();
                        }
                        else if (trimmed.Contains("="))
                        {
                            var parts = trimmed.Split(new char[] { '=' }, 2);
                            if (parts.Length == 2)
                            {
                                var key = parts[0].Trim();
                                var val = parts[1].Trim();
                                if (data.ContainsKey(currentSection))
                                    data[currentSection][key] = val;
                            }
                        }
                    }
                    catch
                    {
                        continue;
                    }
                }
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Error parsing INI file: {e.Message}");
                data = new Dictionary<string, Dictionary<string, string>>();
            }
        }

        public string ReadString(string section, string key, string defaultValue)
        {
            if (data.ContainsKey(section) && data[section].ContainsKey(key))
            {
                return data[section][key];
            }
            return defaultValue;
        }

        public void Write(string section, string key, string value)
        {
            if (!data.ContainsKey(section))
            {
                data[section] = new Dictionary<string, string>();
            }
            if (!data[section].ContainsKey(key) || data[section][key] != value)
            {
                data[section][key] = value;
                _isDirty = true;
            }
        }

        public void Save()
        {
            if (!_isDirty)
            {
                return;
            }

            try
            {
                using (StreamWriter writer = new StreamWriter(_filePath))
                {
                    foreach (var sectionEntry in data)
                    {
                        writer.WriteLine($"[{sectionEntry.Key}]");
                        foreach (var keyValuePair in sectionEntry.Value)
                        {
                            writer.WriteLine($"{keyValuePair.Key} = {keyValuePair.Value}");
                        }
                        writer.WriteLine();
                    }
                }
                _isDirty = false;
                Game.LogTrivial($"ResistPlus: INI file saved successfully to {_filePath}");
            }
            catch (Exception e)
            {
                Game.LogTrivial($"ResistPlus ERROR: Failed to save INI file {_filePath}: {e.Message}");
            }
        }
    }
}