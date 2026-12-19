using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;
using static OuterWildsMCP.Explorer;

namespace OuterWildsMCP
{
    internal sealed class Conversation
    {
        private static readonly MethodInfo Submit = typeof(CharacterDialogueTree).GetMethod(
            "InputDialogueOption", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
        private static readonly FieldInfo Prompt = typeof(SingleInteractionVolume).GetField(
            "_screenPrompt", BindingFlags.Instance | BindingFlags.NonPublic);
        private CharacterDialogueTree owner;
        private SingleInteractionVolume focus;
        private string token;
        private string action;
        private string[] options;
        private string page;
        private float expires;

        internal CharacterDialogueTree SubmittedTree { get; private set; }
        internal object Visible(CharacterDialogueTree tree)
        {
            if (!tree || !tree.InConversation() || OWInput.GetInputMode() != InputMode.Dialogue) return null;
            return Observe(false, null, tree);
        }

        public void Clear()
        {
            if (owner)
            {
                owner.OnEndConversation -= Clear;
                owner.OnAdvancePage -= PageChanged;
            }
            if (focus) focus.OnLoseFocus -= Clear;
            focus = null;
            owner = null;
            token = null;
        }

        private void PageChanged(string node, int number) { Clear(); }

        private object Offer(CharacterDialogueTree tree, string speaker, string line, string verb, string[] choices)
        {
            if (!owner || owner != tree || action != verb || page != line ||
                !options.SequenceEqual(choices) || Time.realtimeSinceStartup >= expires)
            {
                Clear();
                owner = tree;
                page = line;
                action = verb;
                options = choices;
                token = Guid.NewGuid().ToString("N");
                expires = Time.realtimeSinceStartup + 90f;
                owner.OnEndConversation += Clear;
                owner.OnAdvancePage += PageChanged;
                if (verb == "talk")
                {
                    focus = tree.GetInteractVolume() as SingleInteractionVolume;
                    focus.OnLoseFocus += Clear;
                }
            }
            return new {
                speaker, text = line, token, token_seconds_left = Mathf.CeilToInt(expires - Time.realtimeSinceStartup), action,
                options = choices.Select((text, index) => new { option = index + 1, text }).ToArray()
            };
        }

        public object Observe(bool paused, List<ScreenPrompt> prompts, CharacterDialogueTree only = null)
        {
            if (!paused && OWInput.GetInputMode() == InputMode.Dialogue)
            {
                foreach (var tree in only ? new[] { only } : Object.FindObjectsOfType<CharacterDialogueTree>())
                {
                    if (!tree.InConversation()) continue;
                    var box = Field<DialogueBoxVer2>(tree, "_currentDialogueBox");
                    if (!box || !Field<Canvas>(box, "_canvas").isActiveAndEnabled) continue;
                    var name = Field<Text>(box, "_nameTextField");
                    var speaker = name && name.isActiveAndEnabled ? Plain(name.text) : null;
                    if (!box.AreTextEffectsComplete() || box.TimeCompletelyRevealed() < 0.1f)
                    {
                        Clear();
                        return new { speaker, revealing = true };
                    }
                    string text = Plain(Field<Text>(box, "_mainTextField").text);
                    var buttons = Field<List<DialogueOptionUI>>(box, "_optionsUIElements");
                    var choices = buttons.Select(button => Plain(button.textElement.text)).ToArray();
                    if (buttons.Any(button => !button.textElement.isActiveAndEnabled) ||
                        choices.Length != Field<List<DialogueOption>>(box, "_displayedOptions").Count ||
                        (choices.Length == 0) != (box.GetSelectedOption() < 0))
                    {
                        Clear();
                        return new { speaker, text, ready = false };
                    }
                    return Offer(tree, speaker, text, choices.Length > 0 ? "choose" : "advance", choices);
                }
            }
            if (!paused && prompts != null && prompts.Count > 0 && OWInput.GetInputMode() == InputMode.Character)
            {
                foreach (var tree in Object.FindObjectsOfType<CharacterDialogueTree>())
                {
                    var volume = tree.GetInteractVolume() as SingleInteractionVolume;
                    // InteractReceiver.Start disables its own Update. The player detector drives focus.
                    if (!volume || !volume.gameObject.activeInHierarchy || !volume.IsFocused() || tree.InConversation()) continue;
                    var prompt = (ScreenPrompt)Prompt.GetValue(volume);
                    if (prompt != null && prompts.Contains(prompt))
                        return Offer(tree, null, PromptText(prompt), "talk", Array.Empty<string>());
                }
            }
            Clear();
            return null;
        }

        public object Act(JObject request, bool paused, List<ScreenPrompt> prompts, Action beforeSubmit)
        {
            bool expired = token == (string)request["token"] && Time.realtimeSinceStartup >= expires;
            var visible = Observe(paused, prompts);
            bool read = (string)request["action"] == "read";
            if (!owner || token != (string)request["token"] ||
                (read ? action != "advance" && action != "choose" : action != (string)request["action"]))
                return new { status = "stale", token_reason = expired ? "expired" : "conversation_changed", message = "对话或焦点已变化，请重新观察。" };
            SubmittedTree = owner;
            if (read)
            {
                beforeSubmit();
                return new { status = "reading", visible };
            }
            if (request["option"] != null && request["option"].Type != JTokenType.Null &&
                request["option"].Type != JTokenType.Integer) return new { status = "invalid_option" };
            int? option = (int?)request["option"];
            if ((action == "choose") != option.HasValue || option < 1 || option > options.Length)
                return new { status = "invalid_option" };

            var tree = owner;
            string verb = action;
            Clear(); // Consume before entering native code, including when a callback throws.
            beforeSubmit();
            if (verb == "talk") tree.StartConversation();
            else if (!(bool)Submit.Invoke(tree, new object[] { option.GetValueOrDefault() - 1 }))
                tree.EndConversation();
            return new { status = "submitted", action = verb, option, in_conversation = tree.InConversation() };
        }
    }
}
