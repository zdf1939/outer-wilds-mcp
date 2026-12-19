using System;
using UnityEngine;
using UnityEngine.UI;
using static OuterWildsMCP.Explorer;

namespace OuterWildsMCP
{
    internal sealed partial class Controls
    {
        private SubmitActionSkipToNextLoop meditation;
        private PopupMenu meditationPopup;

        // The game's menu owns both the unlock and temporary restrictions.
        // Never infer availability from a save flag or force a hidden button on.
        private SubmitActionSkipToNextLoop MeditationButton()
        {
            if (PauseToken == null || !OwnMenu() || PlayerState.IsDead()) return null;
            var button = Field<GameObject>(pauseMenu, "_skipToNextLoopButton");
            var action = Field<SubmitAction>(pauseMenu, "_endCurrentLoopAction") as SubmitActionSkipToNextLoop;
            if (!button || !button.activeInHierarchy || !action || !action.isActiveAndEnabled ||
                action.gameObject != button || !Field<bool>(action, "_confirmPopupEnabled")) return null;
            var selectable = button.GetComponent<Selectable>();
            if (!MenuGuard.Ready(selectable, action)) return null;
            var popup = action.GetPopupMenu();
            if (!popup || popup.IsMenuEnabled() || popup.EventsHaveListeners()) return null;
            return action;
        }

        internal bool CanMeditate => MeditationButton() != null;

        private static bool ManualMenuInput() =>
            (Application.isFocused && OWInput.GetNewlyPressedKeyCode() != KeyCode.None) ||
            InputLibrary.menuConfirm.IsNewlyPressed() || InputLibrary.escape.IsNewlyPressed() ||
            PhysicalInput() || InputLibrary.confirm.IsNewlyPressed() || InputLibrary.select.IsNewlyPressed() ||
            InputLibrary.up.IsNewlyPressed() || InputLibrary.down.IsNewlyPressed() ||
            InputLibrary.left.IsNewlyPressed() || InputLibrary.right.IsNewlyPressed();

        private object Meditate(string given)
        {
            CheckMenu();
            if (PauseToken == null || given != PauseToken)
                return new { status = "stale", token_reason = "menu_changed" };
            var action = MeditationButton();
            if (!action) return new { status = "unavailable", action = "meditate" };
            // Spend the menu token before the first native submit, including on interruption.
            PauseToken = null;
            meditation = action;
            meditationPopup = action.GetPopupMenu();
            action.Submit();
            return null;
        }

        internal object ConfirmMeditation()
        {
            bool uninterrupted = watchingMenu;
            watchingMenu = false;
            var action = meditation;
            var popup = meditationPopup;
            meditation = null;
            meditationPopup = null;
            var interrupted = new { status = "interrupted", action = "meditate" };
            var stack = MenuStackManager.SharedInstance;
            if (!uninterrupted || !PlayScene || PlayerState.IsDead() || !pauseMenu || !pauseMenu.IsOpen() ||
                !OWTime.IsPaused(OWTime.PauseType.Menu) || OWInput.GetInputMode() != InputMode.Menu ||
                !action || !action.enabled || Field<SubmitAction>(pauseMenu, "_endCurrentLoopAction") != action ||
                !popup || action.GetPopupMenu() != popup || !popup.IsMenuEnabled() ||
                stack == null || stack.GetMenuCount() != 2 || stack.Peek() != popup ||
                ManualMenuInput()) return interrupted;

            // Exit uses the same confirmation surface. Check its owner and localized
            // question again on the frame we actually press the native OK button.
            var listeners = Field<Delegate>(popup, "OnPopupConfirm")?.GetInvocationList();
            var ok = MenuGuard.VisibleOk(popup, out _, UITextType.PauseMeditate);
            if (listeners == null || listeners.Length != 1 || !ReferenceEquals(listeners[0].Target, action) ||
                !ok) return interrupted;
            ok.Submit();
            return new { status = PlayerState.IsDead() ? "meditating" : "unknown", action = "meditate" };
        }
    }
}
