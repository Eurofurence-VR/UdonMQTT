using UnityEditor;
using UnityEngine;

public class ModemLEDPlacerWindow : EditorWindow
{
    private Material targetMaterial;
    private Texture2D mainTex;

    private enum LedId
    {
        RD,
        TD,
        CD,
        OH,
        AA,
        HS,
        DTR,
        MR,
        PWR
    }

    private LedId currentLed = LedId.RD;

    // Preview settings
    private float previewScale = 1.0f;
    private Vector2 previewScroll;

    // Default size for new placements
    private Vector2 defaultSize = new Vector2(0.015f, 0.015f);

    [MenuItem("OTT Labs/UdonMQTT/Modem LED Placer")]
    public static void ShowWindow()
    {
        var win = GetWindow<ModemLEDPlacerWindow>("Modem LED Placer");
        win.minSize = new Vector2(400, 300);
    }

    private void OnGUI()
    {
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Modem LED UV Placer", EditorStyles.boldLabel);

        EditorGUI.BeginChangeCheck();
        targetMaterial = EditorGUILayout.ObjectField("Material", targetMaterial, typeof(Material), false) as Material;
        if (EditorGUI.EndChangeCheck())
        {
            UpdateMainTex();
        }

        if (targetMaterial == null)
        {
            EditorGUILayout.HelpBox("Assign a material that uses the modem LED shader.", MessageType.Info);
            return;
        }

        if (mainTex == null)
        {
            EditorGUILayout.HelpBox("Material has no _MainTex assigned.", MessageType.Warning);
        }

        EditorGUILayout.Space();

        currentLed = (LedId)EditorGUILayout.EnumPopup("Current LED", currentLed);

        EditorGUILayout.LabelField("Preview Settings", EditorStyles.boldLabel);
        previewScale = EditorGUILayout.Slider("Preview Scale", previewScale, 0.25f, 4.0f);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Default LED Size (UV)", EditorStyles.boldLabel);
        defaultSize = EditorGUILayout.Vector2Field("New LED Size", defaultSize);

        EditorGUILayout.Space();

        // Draw texture preview and handle clicks
        if (mainTex != null)
        {
            DrawTexturePreviewWithClick();
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Selected LED Properties", EditorStyles.boldLabel);
        DrawCurrentLedProperties();
    }

    private void UpdateMainTex()
    {
        mainTex = null;
        if (targetMaterial != null && targetMaterial.HasProperty("_MainTex"))
        {
            mainTex = targetMaterial.GetTexture("_MainTex") as Texture2D;
        }
    }

    private void DrawTexturePreviewWithClick()
    {
        float texWidth = mainTex.width * previewScale;
        float texHeight = mainTex.height * previewScale;

        Rect rect = GUILayoutUtility.GetRect(texWidth, texHeight, GUILayout.ExpandWidth(false), GUILayout.ExpandHeight(false));
        rect = new Rect(rect.x, rect.y, texWidth, texHeight);

        // Scroll view in case the texture gets bigger than the window
        previewScroll = GUI.BeginScrollView(
            new Rect(rect.x, rect.y, position.width - 20, texHeight + 10),
            previewScroll,
            new Rect(rect.x, rect.y, texWidth, texHeight)
        );

        GUI.DrawTexture(rect, mainTex, ScaleMode.ScaleToFit, false);

        // Handle mouse events
        Event e = Event.current;
        if (e.type == EventType.MouseDown && e.button == 0)
        {
            if (rect.Contains(e.mousePosition))
            {
                Vector2 local = e.mousePosition - rect.position;
                Vector2 uv = new Vector2(
                    Mathf.Clamp01(local.x / rect.width),
                    Mathf.Clamp01(1.0f - (local.y / rect.height)) // flip Y
                );

                SetCurrentLedUV(uv);
                SetCurrentLedSize(defaultSize);

                Repaint();
            }
        }

        // Draw a small marker at current LED UV
        Vector2 ledUV;
        if (TryGetCurrentLedUV(out ledUV))
        {
            Vector2 markerPos = new Vector2(
                rect.x + ledUV.x * rect.width,
                rect.y + (1.0f - ledUV.y) * rect.height
            );
            float r = 4f;
            Rect markerRect = new Rect(markerPos.x - r, markerPos.y - r, r * 2, r * 2);
            EditorGUI.DrawRect(markerRect, Color.green);
        }

        GUI.EndScrollView();
    }

    private string GetUVPropertyName(LedId led)
    {
        switch (led)
        {
            case LedId.RD: return "_RD_UV";
            case LedId.TD: return "_TD_UV";
            case LedId.CD: return "_CD_UV";
            case LedId.OH: return "_OH_UV";
            case LedId.AA: return "_AA_UV";
            case LedId.HS: return "_HS_UV";
            case LedId.DTR: return "_DTR_UV";
            case LedId.MR: return "_MR_UV";
            case LedId.PWR: return "_PWR_UV";
        }
        return null;
    }

    private string GetSizePropertyName(LedId led)
    {
        switch (led)
        {
            case LedId.RD: return "_RD_Size";
            case LedId.TD: return "_TD_Size";
            case LedId.CD: return "_CD_Size";
            case LedId.OH: return "_OH_Size";
            case LedId.AA: return "_AA_Size";
            case LedId.HS: return "_HS_Size";
            case LedId.DTR: return "_DTR_Size";
            case LedId.MR: return "_MR_Size";
            case LedId.PWR: return "_PWR_Size";
        }
        return null;
    }

    private bool TryGetCurrentLedUV(out Vector2 uv)
    {
        uv = Vector2.zero;
        string prop = GetUVPropertyName(currentLed);
        if (string.IsNullOrEmpty(prop) || targetMaterial == null || !targetMaterial.HasProperty(prop))
            return false;

        Vector4 v = targetMaterial.GetVector(prop);
        uv = new Vector2(v.x, v.y);
        return true;
    }

    private bool TryGetCurrentLedSize(out Vector2 size)
    {
        size = defaultSize;
        string prop = GetSizePropertyName(currentLed);
        if (string.IsNullOrEmpty(prop) || targetMaterial == null || !targetMaterial.HasProperty(prop))
            return false;

        Vector4 v = targetMaterial.GetVector(prop);
        size = new Vector2(v.x, v.y);
        return true;
    }

    private void SetCurrentLedUV(Vector2 uv)
    {
        string prop = GetUVPropertyName(currentLed);
        if (string.IsNullOrEmpty(prop) || targetMaterial == null || !targetMaterial.HasProperty(prop))
            return;

        Vector4 v = targetMaterial.GetVector(prop);
        v.x = uv.x;
        v.y = uv.y;
        targetMaterial.SetVector(prop, v);
        EditorUtility.SetDirty(targetMaterial);
    }

    private void SetCurrentLedSize(Vector2 size)
    {
        string prop = GetSizePropertyName(currentLed);
        if (string.IsNullOrEmpty(prop) || targetMaterial == null || !targetMaterial.HasProperty(prop))
            return;

        Vector4 v = targetMaterial.GetVector(prop);
        v.x = size.x;
        v.y = size.y;
        targetMaterial.SetVector(prop, v);
        EditorUtility.SetDirty(targetMaterial);
    }

    private void DrawCurrentLedProperties()
    {
        if (targetMaterial == null)
            return;

        Vector2 uv;
        Vector2 size;
        TryGetCurrentLedUV(out uv);
        TryGetCurrentLedSize(out size);

        EditorGUI.BeginChangeCheck();
        uv = EditorGUILayout.Vector2Field("LED UV", uv);
        size = EditorGUILayout.Vector2Field("LED Size", size);

        if (EditorGUI.EndChangeCheck())
        {
            SetCurrentLedUV(uv);
            SetCurrentLedSize(size);
        }
    }
}
