using System;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UI;
using static OuterWildsMCP.Explorer;
using Object = UnityEngine.Object;

namespace OuterWildsMCP
{
    internal sealed class Expedition
    {
        private string offered, token;
        private object profile;
        private float expires;
        private bool submitted;

        public void Reset()
        {
            token = null;
            submitted = false;
            profile = null;
        }

        private static string Available(TitleScreenManager title, out SubmitAction button, out string notice)
        {
            button = null;
            notice = null;
            if (!title || !title.isActiveAndEnabled || !PlayerData.IsLoaded() ||
                !StandaloneProfileManager.SharedInstance.isInitialized ||
                Field<bool>(title, "_sceneLoadStarted") || Field<bool>(title, "_waitingOnReadDone") ||
                Field<bool>(title, "_waitingOnBrokenDataResponse"))
                return null;
            var overlay = MenuStackManager.SharedInstance.Peek();
            if (overlay)
            {
                var popup = Field<PopupMenu>(title, "_okCancelPopup");
                if (!popup || popup != overlay || !popup.IsMenuEnabled()) return null;
                var label = Field<Text>(popup, "_labelText");
                var ok = Field<SubmitAction>(popup, "_okAction");
                // Only allow the game's single-button DLC information notices.
                if (!label || !label.isActiveAndEnabled || !ok || !ok.isActiveAndEnabled ||
                    (label.text != UITextLibrary.GetString(UITextType.MenuMessage_ReducedFrightOptionAvail) &&
                     label.text != UITextLibrary.GetString(UITextType.MenuMessage_NewExhibit))) return null;
                button = ok;
                notice = Plain(label.text);
                return "acknowledge";
            }
            // The top-level menu is outside the MenuStack and reports IsMenuEnabled=false
            // even while selectable. The title animation releases its raycast blocker.
            var blocker = Field<CanvasGroup>(title, "_titleMenuRaycastBlocker");
            if (!blocker || blocker.blocksRaycasts || !PlayerData.RanFirstRunGammaSetup()) return null;
            bool resume = Field<GameObject>(title, "_resumeGameObject").activeInHierarchy;
            var save = StandaloneProfileManager.SharedInstance.currentProfileGameSave;
            if (save == null || resume != (save.loopCount > 1)) return null;
            var selectable = Field<Selectable>(title, resume ? "_resumeGameButton" : "_newGameButton");
            var candidate = Field<SubmitActionLoadScene>(title, resume ? "_resumeGameAction" : "_newGameAction");
            if (!selectable || !selectable.isActiveAndEnabled || !selectable.IsInteractable() ||
                !candidate || !candidate.isActiveAndEnabled ||
                (bool)typeof(SubmitActionConfirm).GetField("_confirmPopupEnabled",
                    BindingFlags.NonPublic | BindingFlags.Instance).GetValue(candidate)) return null;
            button = candidate;
            return resume ? "resume" : "start";
        }

        public object Execute(JObject request)
        {
            var title = Object.FindObjectOfType<TitleScreenManager>();
            string action = Available(title, out var button, out var notice);
            var active = StandaloneProfileManager.SharedInstance.currentProfile;
            bool expired = token == (string)request["token"] && Time.realtimeSinceStartup >= expires;
            if (action == null || !ReferenceEquals(profile, active) || action + notice != offered || Time.realtimeSinceStartup >= expires)
            {
                profile = active;
                token = null;
                offered = action + notice;
            }
            if ((string)request["op"] == "expedition")
            {
                if (submitted || action == null || action != (string)request["action"] ||
                    token == null || token != (string)request["token"]) return new { status = "stale", token_reason = expired ? "expired" : "menu_changed" };
                token = null;
                submitted = action != "acknowledge";
                button.Submit();
                return new { status = "submitted", action };
            }
            if (!submitted && action != null && token == null)
            {
                token = Guid.NewGuid().ToString("N");
                expires = Time.realtimeSinceStartup + 120f;
            }
            return new {
                status = "title", notice,
                expedition = token == null ? null : new { action, token, token_seconds_left = Mathf.CeilToInt(expires - Time.realtimeSinceStartup) },
                message = submitted ? "探险正在加载。" : token == null ? "等待主菜单。首次运行请在游戏中完成亮度、档案和弹窗设置。" : null
            };
        }
    }
}
