using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

namespace BFOnline.Menu
{
    /// <summary>Developer tool: writes the game's real UI hierarchy to BepInEx\ui-dump.txt so new screens can copy it.</summary>
    public static class UiDump
    {
        public static void Run(string path)
        {
            var sb = new StringBuilder();
            var menus = Resources.FindObjectsOfTypeAll<UIMenuBase>().OrderBy(m => m.MenuID.ToString()).ToArray();
            sb.AppendLine("MENUS: " + string.Join(", ", menus.Select(m => m.MenuID + ":" + m.GetType().Name + (m.gameObject.activeInHierarchy ? "*" : ""))));
            foreach (var m in menus)
            {
                if (m.MenuID != UIMenuBase.MenuType.Main && m.MenuID != UIMenuBase.MenuType.Pause &&
                    m.MenuID != UIMenuBase.MenuType.Options && m.MenuID != UIMenuBase.MenuType.Lobby) continue;
                sb.AppendLine();
                sb.AppendLine("=================== " + m.MenuID + " (" + m.GetType().FullName + ")");
                sb.AppendLine("parent: " + PathOf(m.transform.parent));
                Walk(m.transform, 0, sb);
            }
            File.WriteAllText(path, sb.ToString());
        }

        private static string PathOf(Transform t)
        {
            var s = t == null ? "" : t.name;
            while (t != null && t.parent != null) { t = t.parent; s = t.name + "/" + s; }
            return s;
        }

        private static void Walk(Transform t, int depth, StringBuilder sb)
        {
            if (depth > 9) return;
            var pad = new string(' ', depth * 2);
            var go = t.gameObject;
            var rt = t as RectTransform;
            sb.Append(pad).Append(go.activeSelf ? "" : "(off) ").Append(go.name).Append("  [");
            sb.Append(string.Join(",", go.GetComponents<Component>().Where(c => c != null && !(c is Transform)).Select(c => c.GetType().Name).ToArray())).Append("]");
            if (rt != null)
                sb.AppendFormat("  anch({0:0.##},{1:0.##})-({2:0.##},{3:0.##}) pos({4:0.#},{5:0.#}) size({6:0.#},{7:0.#}) piv({8:0.##},{9:0.##}) scale({10:0.##})",
                    rt.anchorMin.x, rt.anchorMin.y, rt.anchorMax.x, rt.anchorMax.y, rt.anchoredPosition.x, rt.anchoredPosition.y, rt.sizeDelta.x, rt.sizeDelta.y, rt.pivot.x, rt.pivot.y, rt.localScale.x);
            sb.AppendLine();

            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                var img = c as Image;
                if (img != null) sb.AppendLine(pad + "   . Image sprite=" + (img.sprite != null ? img.sprite.name + " " + (img.sprite.texture != null ? img.sprite.texture.name : "") : "null") + " type=" + img.type + " color=" + img.color + " mat=" + (img.material != null ? img.material.name : "null") + " raycast=" + img.raycastTarget);
                var tmp = c as TMPro.TMP_Text;
                if (tmp != null) sb.AppendLine(pad + "   . TMP text='" + tmp.text + "' font=" + (tmp.font != null ? tmp.font.name : "null") + " size=" + tmp.fontSize + " color=" + tmp.color + " align=" + tmp.alignment + " mat=" + (tmp.fontSharedMaterial != null ? tmp.fontSharedMaterial.name : "null"));
                var sel = c as Selectable;
                if (sel != null) sb.AppendLine(pad + "   . Selectable " + sel.GetType().Name + " transition=" + sel.transition + " nav=" + sel.navigation.mode + " interactable=" + sel.interactable + " onClick=" + OnClickTargets(sel));
                var anim = c as Animator;
                if (anim != null) sb.AppendLine(pad + "   . Animator controller=" + (anim.runtimeAnimatorController != null ? anim.runtimeAnimatorController.name : "null"));
                var le = c as LayoutGroup;
                if (le != null) sb.AppendLine(pad + "   . " + le.GetType().Name + " spacing=" + (c is HorizontalOrVerticalLayoutGroup ? ((HorizontalOrVerticalLayoutGroup)c).spacing.ToString() : "") + " padding=" + le.padding + " align=" + le.childAlignment);
                var cl = c as CanvasGroup; if (cl != null) sb.AppendLine(pad + "   . CanvasGroup alpha=" + cl.alpha);
                var cv = c as Canvas; if (cv != null) sb.AppendLine(pad + "   . Canvas mode=" + cv.renderMode + " sortingOrder=" + cv.sortingOrder);

                // custom game scripts: dump their public instance fields so we know what to wire up
                var type = c.GetType();
                if (type.Assembly.GetName().Name == "Assembly-CSharp" && !(c is UIMenuBase && depth > 0))
                {
                    foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        object v; try { v = f.GetValue(c); } catch { continue; }
                        string vs = v == null ? "null" : (v is UnityEngine.Object ? ((UnityEngine.Object)v).name + ":" + v.GetType().Name : (v is System.Collections.IEnumerable && !(v is string) ? "[enumerable]" : v.ToString()));
                        sb.AppendLine(pad + "   . " + type.Name + "." + f.Name + " = " + vs);
                    }
                }
            }
            foreach (Transform child in t) Walk(child, depth + 1, sb);
        }

        private static string OnClickTargets(Selectable sel)
        {
            var b = sel as Button; if (b == null) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < b.onClick.GetPersistentEventCount(); i++)
                sb.Append(b.onClick.GetPersistentTarget(i)?.GetType().Name).Append('.').Append(b.onClick.GetPersistentMethodName(i)).Append(' ');
            return sb.ToString();
        }
    }
}
