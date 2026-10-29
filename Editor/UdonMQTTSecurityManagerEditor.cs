#if UNITY_EDITOR
// Inspector and scene helpers for the UdonMQTT Security Manager.
// Developed by Cyrie. MIT licensed, see LICENSE in the package root.
using System;
using System.Collections.Generic;
using UdonSharpEditor;
using UnityEditor;
using UnityEngine;
using VRC.Udon;

[CustomEditor(typeof(UdonMQTTSecurityManager))]
public class UdonMQTTSecurityManagerEditor : UnityEditor.Editor
{
    private const string PrefabGuid = "c543802b09e7405eabdef29805d885b1";
    private static readonly string[] RoleNames = { "player", "master (not trusted)", "trusted master", "instance owner" };

    public override void OnInspectorGUI()
    {
        if (UdonSharpGUI.DrawDefaultUdonSharpBehaviourHeader(target)) return;

        serializedObject.Update();
        DrawPropertiesExcluding(serializedObject, "m_Script");
        serializedObject.ApplyModifiedProperties();

        var sec = (UdonMQTTSecurityManager)target;
        EditorGUILayout.Space(6);
        foreach (var warning in Validate(serializedObject))
            EditorGUILayout.HelpBox(warning, MessageType.Warning);

        EditorGUILayout.HelpBox(
            "Instance owner: always manages. isInstanceOwner is false in Public and Group instances (and in Build & Test); " +
            "there only a whitelisted master manages, or nobody and the automatic selection runs.\n" +
            "Masters: isMaster alone is never trusted (the master changes whenever the current one leaves or sleeps). " +
            "Only with the toggle on AND the name whitelisted.\n" +
            "Names: copy them from vrchat.com. Compared trimmed, '.' and U+2024 equal.",
            MessageType.Info);

        EditorGUILayout.Space(4);
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Wire into the UdonMQTT Managers in this scene", GUILayout.Height(24)))
                Debug.Log("[UdonMQTTSecurity] " + WireManagers(sec));
            if (GUILayout.Button("Select managers", GUILayout.Width(120), GUILayout.Height(24)))
            {
                var managers = FindManagers();
                Selection.objects = managers.ConvertAll(m => (UnityEngine.Object)m.gameObject).ToArray();
            }
        }

        if (!EditorApplication.isPlaying) return;

        EditorGUILayout.Space(6);
        EditorGUILayout.LabelField("Live (play mode)", EditorStyles.boldLabel);
        var backing = UdonSharpEditorUtility.GetBackingUdonBehaviour(sec);
        if (backing == null)
        {
            EditorGUILayout.HelpBox("No backing UdonBehaviour.", MessageType.None);
            return;
        }
        try
        {
            backing.SendCustomEvent("_u_EditorRefreshState");
            string ingress = Get<string>(backing, "editorIngressName");
            int ingressId = Get<int>(backing, "editorIngressPlayerId");
            int role = Get<int>(backing, "editorLocalRole");
            EditorGUILayout.LabelField("Ingress", (ingressId < 0 ? "nobody" : ingress + " (#" + ingressId + ")") + "  [" + Get<string>(backing, "editorIngressSource") + "]");
            EditorGUILayout.LabelField("Chosen", string.IsNullOrEmpty(Get<string>(backing, "editorOverride")) ? "automatic" : Get<string>(backing, "editorOverride"));
            EditorGUILayout.LabelField("Enabled", Get<bool>(backing, "editorEnabled") ? "yes" : "NO (kill switch)");
            EditorGUILayout.LabelField("Local player", RoleNames[Mathf.Clamp(role, 0, 3)] + (Get<bool>(backing, "editorCanManage") ? ", may manage" : "") + (Get<bool>(backing, "editorIsAuthority") ? ", authority" : ""));
            EditorGUILayout.LabelField("Instance owner", Or(Get<string>(backing, "editorInstanceOwner"), "none"));
            EditorGUILayout.LabelField("Master", Or(Get<string>(backing, "editorMaster"), "none"));
            EditorGUILayout.LabelField("Object owner", Or(Get<string>(backing, "editorObjectOwner"), "none"));
            EditorGUILayout.LabelField("Runtime masters", Or(Get<string>(backing, "editorRuntimeMasters"), "none"));
            EditorGUILayout.LabelField("Runtime bridge list", Or(Get<string>(backing, "editorRuntimeIngress"), "none"));
            EditorGUILayout.LabelField("Phone", Or(Get<string>(backing, "editorPhone"), "nobody"));
            EditorGUILayout.LabelField("Persistence", Or(Get<string>(backing, "editorPersist"), "off"));
            EditorGUILayout.LabelField("State", "seq " + Get<int>(backing, "editorSeq") + (Get<bool>(backing, "editorHaveState") ? ", validated" : ", defaults") + ", " + Get<int>(backing, "editorListeners") + " listener(s)");
            if (GUILayout.Button("Run _EDITOR_TEST", GUILayout.Height(22))) backing.SendCustomEvent("_EDITOR_TEST");
            Repaint();
        }
        catch (Exception ex)
        {
            EditorGUILayout.HelpBox("Live state unavailable: " + ex.Message, MessageType.None);
        }
    }

    private static string Or(string s, string fallback) => string.IsNullOrEmpty(s) ? fallback : s;

    private static T Get<T>(UdonBehaviour ub, string name)
    {
        object v = ub.GetProgramVariable(name);
        return v is T t ? t : default;
    }

    /// <summary>Configuration warnings for the inspector lists (also used by the menu helper).</summary>
    public static List<string> Validate(SerializedObject so)
    {
        var warnings = new List<string>();
        bool masters = so.FindProperty("allowWhitelistedMasters").boolValue;
        var masterList = Names(so.FindProperty("masterWhitelist"));
        var ingressList = Names(so.FindProperty("ingressWhitelist"));
        if (masters && masterList.Count == 0)
            warnings.Add("'Allow Whitelisted Masters' is on but the master whitelist is empty: only the instance owner can add masters in-world, and that list is not kept between instances.");
        CheckNames("master whitelist", masterList, warnings);
        CheckNames("ingress whitelist", ingressList, warnings);
        return warnings;
    }

    private static List<string> Names(SerializedProperty arr)
    {
        var list = new List<string>();
        if (arr == null) return list;
        for (int i = 0; i < arr.arraySize; i++) list.Add(arr.GetArrayElementAtIndex(i).stringValue ?? "");
        return list;
    }

    private static void CheckNames(string what, List<string> names, List<string> warnings)
    {
        var seen = new HashSet<string>();
        foreach (var raw in names)
        {
            string n = raw.Trim().Replace('․', '.');
            if (n.Length == 0) { warnings.Add("The " + what + " has an empty entry."); continue; }
            if (raw != raw.Trim()) warnings.Add("'" + raw + "' on the " + what + " has leading or trailing spaces (compared trimmed, but tidy it).");
            if (!seen.Add(n)) warnings.Add("'" + n + "' is on the " + what + " twice.");
            foreach (char c in n)
            {
                if (c < 0x20 || c == 0x7F || (c >= 0x200B && c <= 0x200F) || c == 0xFEFF || c == 0x2060 || c == 0xAD)
                {
                    warnings.Add("'" + n + "' on the " + what + " contains an invisible / control character: it will never match a real display name.");
                    break;
                }
            }
        }
    }

    public static List<UdonMQTTManager> FindManagers()
    {
        var list = new List<UdonMQTTManager>();
        foreach (var m in Resources.FindObjectsOfTypeAll<UdonMQTTManager>())
        {
            if (m == null || !m.gameObject.scene.IsValid() || !m.gameObject.scene.isLoaded) continue;
            if (EditorUtility.IsPersistent(m)) continue;
            list.Add(m);
        }
        return list;
    }

    /// <summary>Sets this security manager on every scene UdonMQTTManager that has none (or a different one when force).</summary>
    public static string WireManagers(UdonMQTTSecurityManager sec, bool force = false)
    {
        int wired = 0, kept = 0;
        foreach (var m in FindManagers())
        {
            var so = new SerializedObject(m);
            var prop = so.FindProperty("securityManager");
            if (prop == null) continue;
            if (prop.objectReferenceValue != null && !force) { kept++; continue; }
            prop.objectReferenceValue = sec;
            so.ApplyModifiedProperties();
            PrefabUtility.RecordPrefabInstancePropertyModifications(m);
            wired++;
        }
        if (wired > 0) UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(sec.gameObject.scene);
        return "wired " + wired + " manager(s)" + (kept > 0 ? ", " + kept + " already had a security manager" : "") + (wired + kept == 0 ? " (no UdonMQTT Manager in the scene)" : "");
    }

    /// <summary>Adds the prefab to the open scene (or reuses the existing one) and wires every manager to it.</summary>
    [MenuItem("OTT Labs/UdonMQTT/Add Security Manager To Scene")]
    public static void AddToScene()
    {
        Debug.Log("[UdonMQTTSecurity] " + AddToSceneAndWire());
    }

    public static string AddToSceneAndWire()
    {
        UdonMQTTSecurityManager sec = null;
        foreach (var s in Resources.FindObjectsOfTypeAll<UdonMQTTSecurityManager>())
        {
            if (s == null || EditorUtility.IsPersistent(s) || !s.gameObject.scene.IsValid()) continue;
            sec = s;
            break;
        }
        string created = "";
        if (sec == null)
        {
            string path = AssetDatabase.GUIDToAssetPath(PrefabGuid);
            var prefab = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null) return "prefab 'UdonMQTT Security Manager' not found (GUID " + PrefabGuid + ")";
            var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            Undo.RegisterCreatedObjectUndo(go, "Add UdonMQTT Security Manager");
            sec = go.GetComponent<UdonMQTTSecurityManager>();
            if (sec == null) return "the prefab has no UdonMQTTSecurityManager";
            created = "added '" + go.name + "'; ";
        }
        else created = "reusing '" + sec.gameObject.name + "'; ";
        return created + WireManagers(sec);
    }
}
#endif
