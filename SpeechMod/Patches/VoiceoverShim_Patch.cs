using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using Kingmaker.UI.MVVM._VM.Dialog.BookEvent;
using HarmonyLib;
using Kingmaker.Localization;
using Kingmaker.Sound;
using Kingmaker.Visual.Sound;
using UnityEngine;

namespace AiVoiceoverMod.Patches
{
    /// <summary>
    /// WOTR voiceover shim.
    ///
    /// Rogue Trader exposed <c>LocalizedString.GetVoiceOverSound</c>, which returned the event-name
    /// string the game was about to play; the RT shim rewrote that string to <c>ev_&lt;Key&gt;</c> when
    /// it came back empty (i.e. the line had no shipped voiceover).
    ///
    /// WOTR has no such method. Localized voiceover is played through the instance methods
    /// <c>LocalizedString.PlayVoiceOver</c> / <c>PlayCueVoiceOver</c>, which resolve and play internally
    /// and return a <see cref="VoiceOverStatus"/>. We postfix both: when nothing real was played
    /// (<c>PlayingSoundId == 0</c> — the WOTR analogue of RT's empty result), we post our pre-rendered
    /// bank event <c>ev_&lt;Key&gt;</c> for the same emitter. This is true GUID (Text.Key) resolution and
    /// covers every voiced surface, dialog cues included. Duplicate suppression is handled downstream by
    /// <c>AkSoundEngine_Patch</c>.
    /// </summary>
    [HarmonyPatch]
    public class VoiceoverShim_Patch
    {
        [HarmonyPatch(typeof(LocalizedString), nameof(LocalizedString.PlayVoiceOver))]
        [HarmonyPostfix]
        public static void PlayVoiceOver_Postfix(LocalizedString __instance, MonoBehaviour target, VoiceOverStatus __result)
        {
            TryPlayBankEvent(__instance, target, __result);
        }

        [HarmonyPatch(typeof(LocalizedString), "PlayCueVoiceOver")]
        [HarmonyPostfix]
        public static void PlayCueVoiceOver_Postfix(LocalizedString __instance, MonoBehaviour target, VoiceOverStatus __result)
        {
            TryPlayBankEvent(__instance, target, __result);
        }

        [ThreadStatic] private static LocalizedString pending;

        // Replace only the book queue call. Leave ordinary dialogue on the existing path.
        [HarmonyPatch(typeof(BookEventVM), "OnUpdate")]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> instructions) {
            var target = AccessTools.Method(typeof(LocalizedString), "PlayVoiceOver", new Type[]{typeof(MonoBehaviour)});
            var replacement = AccessTools.Method(typeof(VoiceoverShim_Patch), nameof(PlayBook));
            int matches = 0;
            var codes = new List<CodeInstruction>(instructions);
            foreach (var code in codes) {
                if (code.opcode == OpCodes.Callvirt && Equals(code.operand, target)) {
                    matches++;
                }
            }
            if (matches != 1) {
                Debug.LogWarning("[AIVO] Unexpected book playback call count: " + matches);
                return codes;
            }
            foreach (var code in codes) {
                if (code.opcode == OpCodes.Callvirt && Equals(code.operand, target)) {
                    code.opcode = OpCodes.Call;
                    code.operand = replacement;
                }
            }
            return codes;
        }

        public static VoiceOverStatus PlayBook(LocalizedString text, MonoBehaviour speaker) {
            if (text == null) return null;
            if (!Main.Enabled) return text.PlayVoiceOver(speaker);
            // This shared date label stays visible. A null status advances the queue immediately.
            const string dateHeading = "1c5125b9-056b-401e-901d-ebc7208bb796";
            var resolved = text.Shared != null && text.Shared.String != null ? text.Shared.String : text;
            if (resolved.Key == dateHeading) return null;
            var previous = pending;
            VoiceOverStatus native;
            try {
                pending = text;
                native = text.PlayVoiceOver(speaker);
            } finally { pending = previous; }
            if (native != null && native.PlayingSoundId != 0) return native;

            try {
                string key = resolved.Key;
                if (string.IsNullOrEmpty(key)) return null;
                var obj = speaker != null ? speaker.gameObject : SoundState.Get2DSoundObject();
                if (!obj) return null;
                var status = new VoiceOverStatus();
                status.PlayingSoundId = SoundEventsManager.PostEvent("evt_" + key, obj,
                    (uint)AkCallbackType.AK_EndOfEvent, status.HandleCallback, null);
                if (status.PlayingSoundId == 0) {
                    Debug.LogWarning("Skipped unavailable event " + key);
                    return null;
                }
                return status;
            } catch(Exception ex) {
                Debug.LogException(ex);
                return null;
            }
        }

        private static void TryPlayBankEvent(LocalizedString localizedString, MonoBehaviour target, VoiceOverStatus result)
        {
            // PlayVoiceOver delegates to PlayCueVoiceOver. Skip both fallback posts for this request.
            if (!Main.Enabled || (pending != null && ReferenceEquals(pending, localizedString)))
                return;

            // The game already played a real (shipped) voiceover for this line; don't talk over it.
            if (result != null && result.PlayingSoundId != 0)
                return;

            var key = localizedString?.Key;
            if (string.IsNullOrEmpty(key))
                return;

            var obj = target != null ? target.gameObject : SoundState.Get2DSoundObject();

#if DEBUG
            Debug.Log("FIXING (Static): ev_" + key);
#endif
            SoundEventsManager.PostEvent("evt_" + key, obj);
        }

        [HarmonyPatch(typeof(SoundState), nameof(SoundState.StopDialog))]
        [HarmonyPostfix]
        public static void StopDialogPostfix()
        {
            SoundEventsManager.PostEvent("ev_stop_aivo", null);
        }
    }
}
