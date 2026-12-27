using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

public class LeRobotMaskReplayer : MonoBehaviour
{
    [Header("Cameras & Shader (Same as DataLogger)")]
    public Camera wristCamera;              // 480x360
    public Camera exteriorCamera2;          // 950x550 (Top-Down)
    public Shader segmentationShader;       // Hidden/SegmentationID

    [Header("Robot References (Same as DataLogger)")]
    public Transform robotRoot;             // Real physics fr3 root
    public ArticulationBody rootArticulation; // fr3_link0 (for TeleportRoot)
    public ArticulationBody leftFinger;
    public ArticulationBody rightFinger;

    [Header("Scene Objects")]
    public Transform destinationTray;
    public Transform[] tools;               // All 5 surgical tools (scalpel, tweezers, needle_holder, langenbeck, clamp)

    [Header("Dataset Folder")]
    public string datasetRoot = "D:/ML/RobotLearning/dataset_fr3_pick_place";
    public int startEpisode = 0;            // Set e.g. 0..0 to test 1 episode first, or 0..490 for all
    public int endEpisode = 490;

    private List<ArticulationBody> armJoints = new List<ArticulationBody>();
    private RenderTexture wristMaskRT;
    private RenderTexture topDownMaskRT;
    private Texture2D readbackMaskWrist;
    private Texture2D readbackMaskTopDown;

    private Vector3 initialRootPos;
    private Quaternion initialRootRot;
    private Vector3[] initialToolLocalPos;
    private Quaternion[] initialToolLocalRot;
    private float initialTrayLocalY;
    private int activeToolIdx = 0;

    IEnumerator Start()
    {
        // 1. Collect fr3_link1 .. fr3_link7 in exact DataLogger order
        string[] linkNames = {
            "fr3_link1", "fr3_link2", "fr3_link3", "fr3_link4",
            "fr3_link5", "fr3_link6", "fr3_link7"
        };
        var abMap = new Dictionary<string, ArticulationBody>();
        foreach (var ab in robotRoot.GetComponentsInChildren<ArticulationBody>())
            abMap[ab.name] = ab;
        foreach (string name in linkNames)
            if (abMap.TryGetValue(name, out var ab)) armJoints.Add(ab);

        // 2. Cache initial transforms relative to robotRoot
        initialRootPos = robotRoot.position;
        initialRootRot = robotRoot.rotation;

        initialToolLocalPos = new Vector3[tools.Length];
        initialToolLocalRot = new Quaternion[tools.Length];
        for (int i = 0; i < tools.Length; i++)
        {
            initialToolLocalPos[i] = robotRoot.InverseTransformPoint(tools[i].position);
            initialToolLocalRot[i] = tools[i].rotation;
        }
        initialTrayLocalY = robotRoot.InverseTransformPoint(destinationTray.position).y;

        // 3. Allocate R8 single-channel uint8 RenderTextures (0..7 IDs)
        wristMaskRT = new RenderTexture(480, 360, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        wristMaskRT.antiAliasing = 1;
        wristMaskRT.filterMode = FilterMode.Point;
        readbackMaskWrist = new Texture2D(480, 360, TextureFormat.R8, false);

        topDownMaskRT = new RenderTexture(950, 550, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        topDownMaskRT.antiAliasing = 1;
        topDownMaskRT.filterMode = FilterMode.Point;
        readbackMaskTopDown = new Texture2D(950, 550, TextureFormat.R8, false);

        // 4. Loop through existing episode_00000 .. episode_00490 folders
        for (int ep = startEpisode; ep <= endEpisode; ep++)
        {
            string epDir = Path.Combine(datasetRoot, $"episode_{ep:D5}");
            string csvPath = Path.Combine(epDir, "trajectory.csv");
            if (!File.Exists(csvPath)) continue;

            string wristOutDir = Path.Combine(epDir, "wrist_mask");
            string topDownOutDir = Path.Combine(epDir, "topdown_mask");
            Directory.CreateDirectory(wristOutDir);
            Directory.CreateDirectory(topDownOutDir);

            string[] lines = File.ReadAllLines(csvPath);
            if (lines.Length <= 1) continue;

            // Identify which of the 5 tools matches step 0 (state_x_tool, state_y_tool)
            float[] firstState = ParseStateRow(lines[1]);
            SelectMovingTool(firstState);

            for (int rowIdx = 1; rowIdx < lines.Length; rowIdx++)
            {
                if (string.IsNullOrWhiteSpace(lines[rowIdx])) continue;

                string[] cols = lines[rowIdx].Split(',');
                int step = int.Parse(cols[0], CultureInfo.InvariantCulture);
                float[] s = ParseStateRow(lines[rowIdx]);

                ApplyFrameState(s);

                // Let Unity update transforms and attached wristCamera
                yield return new WaitForEndOfFrame();

                string frameName = $"frame_{step:D5}.png";
                SaveMask(wristCamera, wristMaskRT, readbackMaskWrist, Path.Combine(wristOutDir, frameName));
                SaveMask(exteriorCamera2, topDownMaskRT, readbackMaskTopDown, Path.Combine(topDownOutDir, frameName));
            }

            Debug.Log($"[Replayer] Completed episode_{ep:D5} ({lines.Length - 1} frames)");
        }

        Debug.Log("[Replayer] All requested episodes finished!");
    }

    float[] ParseStateRow(string line)
    {
        string[] cols = line.Split(',');
        float[] s = new float[12];
        for (int j = 0; j < 12; j++)
            s[j] = float.Parse(cols[2 + j], CultureInfo.InvariantCulture);
        return s;
    }

    void SelectMovingTool(float[] s0)
    {
        // Reset all 5 tools back to their starting table positions
        for (int i = 0; i < tools.Length; i++)
        {
            tools[i].position = robotRoot.TransformPoint(initialToolLocalPos[i]);
            tools[i].rotation = initialToolLocalRot[i];
        }

        // Exact inverse of DataLogger.WorldToRobotBasePlanar: localPos = (-y, localY, x)
        Vector2 startPlanar = new Vector2(-s0[9], s0[8]);
        float bestDist = float.MaxValue;
        for (int i = 0; i < tools.Length; i++)
        {
            Vector2 homePlanar = new Vector2(initialToolLocalPos[i].x, initialToolLocalPos[i].z);
            float d = Vector2.Distance(homePlanar, startPlanar);
            if (d < bestDist)
            {
                bestDist = d;
                activeToolIdx = i;
            }
        }
    }

    void ApplyFrameState(float[] s)
    {
        // Keep robot base anchored at its exact initial pose
        if (rootArticulation != null)
            rootArticulation.TeleportRoot(initialRootPos, initialRootRot);

        // Set 7-DOF joint angles (radians)
        for (int i = 0; i < 7; i++)
        {
            var drive = armJoints[i].xDrive;
            drive.target = s[i] * Mathf.Rad2Deg;
            armJoints[i].xDrive = drive;
            armJoints[i].jointPosition = new ArticulationReducedSpace(s[i]);
            armJoints[i].jointVelocity = new ArticulationReducedSpace(0f);
        }

        // Set gripper opening (meters -> half per finger)
        float halfWidth = s[7] * 0.5f;
        leftFinger.jointPosition = new ArticulationReducedSpace(halfWidth);
        leftFinger.jointVelocity = new ArticulationReducedSpace(0f);
        rightFinger.jointPosition = new ArticulationReducedSpace(halfWidth);
        rightFinger.jointVelocity = new ArticulationReducedSpace(0f);

        // Exact inverse of DataLogger.WorldToRobotBasePlanar(worldPos) -> (local.z, -local.x)
        float toolLocalY = initialToolLocalPos[activeToolIdx].y;
        Vector3 toolLocal = new Vector3(-s[9], toolLocalY, s[8]);
        tools[activeToolIdx].position = robotRoot.TransformPoint(toolLocal);

        Vector3 trayLocal = new Vector3(-s[11], initialTrayLocalY, s[10]);
        destinationTray.position = robotRoot.TransformPoint(trayLocal);
    }

    void SaveMask(Camera cam, RenderTexture rt, Texture2D tex, string filePath)
    {
        RenderTexture prevTarget = cam.targetTexture;
        RenderTexture prevActive = RenderTexture.active;
        CameraClearFlags prevFlags = cam.clearFlags;
        Color prevBg = cam.backgroundColor;

        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Color.black;
        cam.targetTexture = rt;
        cam.RenderWithShader(segmentationShader, "");

        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        tex.Apply();

        cam.targetTexture = prevTarget;
        cam.clearFlags = prevFlags;
        cam.backgroundColor = prevBg;
        RenderTexture.active = prevActive;

        File.WriteAllBytes(filePath, tex.EncodeToPNG());
    }

    void OnDestroy()
    {
        if (wristMaskRT != null) wristMaskRT.Release();
        if (topDownMaskRT != null) topDownMaskRT.Release();
    }
}
