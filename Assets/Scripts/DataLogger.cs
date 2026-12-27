using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

public class DataLogger : MonoBehaviour
{
    [Header("Cameras (224x224 for Pi-0)")]
    public Camera wristCamera;              // Drag wrist_camera here
    public Camera exteriorCamera;           // Drag exterior_camera_1 here
    public Camera exteriorCamera2;           // Drag exterior_camera_2 here (Optional)
    public int imageWidth = 480;
    public int imageHeight = 360;
    public int topCameraImageWidth = 950;
    public int topCameraImageHeight = 550;

    [Header("Segmentation Mask Settings")]  // [MASK]
    public Shader segmentationShader;       // [MASK] Drag Hidden/SegmentationID here

    [Header("Robot Joints & Gripper (Real FR3)")]
    public Transform robotRoot;             // Drag your real physics fr3 here
    public ArticulationBody leftFinger;     // fr3_leftfinger
    public ArticulationBody rightFinger;    // fr3_rightfinger

    [Header("Dataset Output Settings")]
    public string outputDirectory = "D:/ML/RobotLearning/dataset_fr3_pick_place";
    public string languagePrompt = "pick up the red ball and place it on the green platform";
    public float recordHz = 15f;

    [Header("Runtime Status (Read-Only)")]
    public bool isRecording = false;
    public int recordedStepCount = 0;
    public int savedEpisodesCount = 0;

    [Header("Optional Surgical Task Selector (Leave empty for 2-camera ball mode)")]
    public SurgicalTaskSelector taskSelector;

    private List<ArticulationBody> armJoints = new List<ArticulationBody>();
    private RenderTexture wristRT;
    private RenderTexture exteriorRT;
    private RenderTexture exteriorRT_2;
    private Texture2D readbackTex;
    private Texture2D readbackTexTopDown;

    // [MASK] Pre-allocated zero-GC single-channel uint8 mask buffers
    private RenderTexture wristMaskRT;
    private RenderTexture topDownMaskRT;
    private Texture2D readbackMaskWrist;
    private Texture2D readbackMaskTopDown;

    private string currentTempEpisodeDir;
    private StringBuilder csvBuffer;
    private Coroutine recordCoroutine;

    void Start()
    {
        // Collect the 7 FR3 arm joints in exact kinematic order (link1 -> link7)
        string[] linkNames = {
            "fr3_link1", "fr3_link2", "fr3_link3", "fr3_link4",
            "fr3_link5", "fr3_link6", "fr3_link7"
        };

        var abMap = new Dictionary<string, ArticulationBody>();
        foreach (var ab in robotRoot.GetComponentsInChildren<ArticulationBody>())
            abMap[ab.name] = ab;

        foreach (string name in linkNames)
        {
            if (abMap.TryGetValue(name, out var ab))
                armJoints.Add(ab);
        }

        // Allocate reusable 224x224 RenderTextures for fast zero-GC image capture
        wristRT = new RenderTexture(imageWidth, imageHeight, 24, RenderTextureFormat.ARGB32);
        exteriorRT = new RenderTexture(imageWidth, imageHeight, 24, RenderTextureFormat.ARGB32);
        readbackTex = new Texture2D(imageWidth, imageHeight, TextureFormat.RGB24, false);

        // [MASK] Non-MSAA RenderTexture + R8 single-channel uint8 Texture2D for wrist camera
        if (segmentationShader != null)
        {
            //wristMaskRT = new RenderTexture(imageWidth, imageHeight, 24, RenderTextureFormat.ARGB32);
            wristMaskRT = new RenderTexture(imageWidth, imageHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);

            wristMaskRT.antiAliasing = 1;
            wristMaskRT.filterMode = FilterMode.Point;
            readbackMaskWrist = new Texture2D(imageWidth, imageHeight, TextureFormat.R8, false);
            //readbackMaskWrist = new Texture2D(imageWidth, imageHeight, TextureFormat.RGB24, false); // to have coloured segmentation, for visualization
        }

        if (exteriorCamera2 != null)
        {
            exteriorRT_2 = new RenderTexture(topCameraImageWidth, topCameraImageHeight, 24, RenderTextureFormat.ARGB32);
            readbackTexTopDown = new Texture2D(topCameraImageWidth, topCameraImageHeight, TextureFormat.RGB24, false);

            // [MASK] Non-MSAA RenderTexture + R8 single-channel uint8 Texture2D for top-down camera
            if (segmentationShader != null)
            {
                //topDownMaskRT = new RenderTexture(topCameraImageWidth, topCameraImageHeight, 24, RenderTextureFormat.ARGB32);
                topDownMaskRT = new RenderTexture(topCameraImageWidth, topCameraImageHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                topDownMaskRT.antiAliasing = 1;
                topDownMaskRT.filterMode = FilterMode.Point;
                readbackMaskTopDown = new Texture2D(topCameraImageWidth, topCameraImageHeight, TextureFormat.R8, false);
                //readbackMaskTopDown = new Texture2D(topCameraImageWidth, topCameraImageHeight, TextureFormat.RGB24, false); // to have coloured segmentation, for visualization, renders all r,g and b values.


            }
        }

        Directory.CreateDirectory(outputDirectory);

        // Find the next available episode index so new runs append instead of overwriting.
        while (Directory.Exists(Path.Combine(outputDirectory, $"episode_{savedEpisodesCount:D5}")))
        {
            savedEpisodesCount++;
        }

        WriteDatasetMetadata();
    }

    public void BeginEpisode()
    {
        if (isRecording) return;

        recordedStepCount = 0;
        currentTempEpisodeDir = Path.Combine(outputDirectory, $"_temp_ep_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(currentTempEpisodeDir, "wrist_image"));
        Directory.CreateDirectory(Path.Combine(currentTempEpisodeDir, "exterior_image"));

        if (segmentationShader != null) // [MASK]
            Directory.CreateDirectory(Path.Combine(currentTempEpisodeDir, "wrist_mask"));

        if (exteriorCamera2 != null)
        {
            Directory.CreateDirectory(Path.Combine(currentTempEpisodeDir, "topdown_image"));
            if (segmentationShader != null) // [MASK]
                Directory.CreateDirectory(Path.Combine(currentTempEpisodeDir, "topdown_mask"));
        }

        csvBuffer = new StringBuilder();
        if (taskSelector != null)
        {
            csvBuffer.AppendLine(
                "step,timestamp," +
                "state_j0,state_j1,state_j2,state_j3,state_j4,state_j5,state_j6,state_gripper," +
                "state_x_tool,state_y_tool,state_x_tray,state_y_tray," +
                "action_j0,action_j1,action_j2,action_j3,action_j4,action_j5,action_j6,action_gripper"
            );
        }
        else
        {
            csvBuffer.AppendLine(
            "step,timestamp," +
            "state_j0,state_j1,state_j2,state_j3,state_j4,state_j5,state_j6,state_gripper," +
            "action_j0,action_j1,action_j2,action_j3,action_j4,action_j5,action_j6,action_gripper"
            );
        }
        

        isRecording = true;
        recordCoroutine = StartCoroutine(RecordLoop());
    }

    public void EndEpisode(bool success)
    {
        if (!isRecording) return;

        isRecording = false;
        if (recordCoroutine != null)
            StopCoroutine(recordCoroutine);

        if (success && recordedStepCount > 10)
        {
            File.WriteAllText(Path.Combine(currentTempEpisodeDir, "trajectory.csv"), csvBuffer.ToString());

            // Save per-episode prompt for multi-task LeRobot conversion
            string promptToSave = (taskSelector != null && !string.IsNullOrEmpty(taskSelector.currentPrompt))
                ? taskSelector.currentPrompt
                : languagePrompt;
            File.WriteAllText(Path.Combine(currentTempEpisodeDir, "task.txt"), promptToSave);
            // 

            string finalEpisodeDir = Path.Combine(outputDirectory, $"episode_{savedEpisodesCount:D5}");
            if (Directory.Exists(finalEpisodeDir))
                Directory.Delete(finalEpisodeDir, true);

            Directory.Move(currentTempEpisodeDir, finalEpisodeDir);
            savedEpisodesCount++;
            Debug.Log($"[Logger] Saved {finalEpisodeDir} ({recordedStepCount} steps at {recordHz}Hz)");
        }
        else
        {
            // Automatically discard failed episodes so dataset remains 100% clean
            if (Directory.Exists(currentTempEpisodeDir))
                Directory.Delete(currentTempEpisodeDir, true);
            Debug.LogWarning("[Logger] Discarded failed/short episode.");
        }
    }

    IEnumerator RecordLoop()
    {
        float interval = 1f / recordHz;
        float startTime = Time.time;

        while (isRecording)
        {
            CaptureStep(Time.time - startTime);
            yield return new WaitForSeconds(interval);
        }
    }

    void CaptureStep(float elapsedTime)
    {
        string stepName = $"frame_{recordedStepCount:D5}.png";

        // 1. Capture synchronized RGB frames from both cameras
        SaveCameraFrame(wristCamera, wristRT, readbackTex, Path.Combine(currentTempEpisodeDir, "wrist_image", stepName));
        SaveCameraFrame(exteriorCamera, exteriorRT, readbackTex, Path.Combine(currentTempEpisodeDir, "exterior_image", stepName));

        // [MASK] Capture wrist segmentation mask (480x360)
        if (segmentationShader != null)
        {
            SaveCameraMask(wristCamera, wristMaskRT, readbackMaskWrist, Path.Combine(currentTempEpisodeDir, "wrist_mask", stepName));
        }

        if (exteriorCamera2 != null)
        {
            SaveCameraFrame(exteriorCamera2, exteriorRT_2, readbackTexTopDown, Path.Combine(currentTempEpisodeDir, "topdown_image", stepName));
            // [MASK] Capture top-down segmentation mask (950x550)
            if (segmentationShader != null)
            {
                SaveCameraMask(exteriorCamera2, topDownMaskRT, readbackMaskTopDown, Path.Combine(currentTempEpisodeDir, "topdown_mask", stepName));
            }
        }
        

        // 2. Read 8D Proprioceptive State (7 joint angles in radians + total gripper width in meters)
        float[] state = new float[8];
        float[] action = new float[8];

        for (int i = 0; i < 7; i++)
        {
            // Unity ArticulationBody jointPosition[0] is already in radians
            state[i] = armJoints[i].jointPosition[0];
            // Commanded xDrive.target is in degrees -> convert to radians for Pi-0
            action[i] = armJoints[i].xDrive.target * Mathf.Deg2Rad;
        }

        float leftPos = leftFinger.jointPosition[0];
        float rightPos = Mathf.Abs(rightFinger.jointPosition[0]);
        state[7] = leftPos + rightPos;

        float leftTarget = leftFinger.xDrive.target;
        float rightTarget = Mathf.Abs(rightFinger.xDrive.target);
        action[7] = leftTarget + rightTarget;

        // 3. Append row to trajectory CSV
        if (taskSelector != null && taskSelector.selectedInstrument != null && taskSelector.destinationTray != null)
        {
            Vector2 toolXY = WorldToRobotBasePlanar(taskSelector.selectedInstrument.rb.transform.position);
            Vector2 trayXY = WorldToRobotBasePlanar(taskSelector.destinationTray.position);

            csvBuffer.AppendFormat(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0},{1:F4}," +
                "{2:F6},{3:F6},{4:F6},{5:F6},{6:F6},{7:F6},{8:F6},{9:F6}," +
                "{10:F6},{11:F6},{12:F6},{13:F6}," +
                "{14:F6},{15:F6},{16:F6},{17:F6},{18:F6},{19:F6},{20:F6},{21:F6}\n",
                recordedStepCount, elapsedTime,
                state[0], state[1], state[2], state[3], state[4], state[5], state[6], state[7],
                toolXY.x, toolXY.y, trayXY.x, trayXY.y,
                action[0], action[1], action[2], action[3], action[4], action[5], action[6], action[7]
            );
        }
        else
        {
            csvBuffer.AppendFormat(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0},{1:F4}," +
                "{2:F6},{3:F6},{4:F6},{5:F6},{6:F6},{7:F6},{8:F6},{9:F6}," +
                "{10:F6},{11:F6},{12:F6},{13:F6},{14:F6},{15:F6},{16:F6},{17:F6}\n",
                recordedStepCount, elapsedTime,
                state[0], state[1], state[2], state[3], state[4], state[5], state[6], state[7],
                action[0], action[1], action[2], action[3], action[4], action[5], action[6], action[7]
            );
        }

        recordedStepCount++;
    }

    Vector2 WorldToRobotBasePlanar(Vector3 worldPos)
    {
        if (robotRoot != null)
        {
            Vector3 localPos = robotRoot.InverseTransformPoint(worldPos);
            return new Vector2(localPos.z, -localPos.x);
        }
        return new Vector2(worldPos.z, -worldPos.x);
    }

    void SaveCameraFrame(Camera cam, RenderTexture rt, Texture2D tex, string filePath)
    {
        RenderTexture prevTarget = cam.targetTexture;
        RenderTexture prevActive = RenderTexture.active;

        cam.targetTexture = rt;
        cam.Render();

        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        tex.Apply();

        cam.targetTexture = prevTarget;
        RenderTexture.active = prevActive;

        File.WriteAllBytes(filePath, tex.EncodeToPNG());
    }

    // [MASK] Renders single-channel uint8 ClassID PNG with no MSAA or lighting
    void SaveCameraMask(Camera cam, RenderTexture rt, Texture2D tex, string filePath)
    {
        RenderTexture prevTarget = cam.targetTexture;
        RenderTexture prevActive = RenderTexture.active;
        CameraClearFlags prevFlags = cam.clearFlags;
        Color prevBg = cam.backgroundColor;
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Color.black; // Pixel value 0 = Background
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

    void WriteDatasetMetadata()
    {
        int stateDim = (taskSelector != null) ? 12 : 8; // if surgerical method, then 12 states, or else only 8 states.
        string metaPath = Path.Combine(outputDirectory, "dataset_info.json");
        string json = "{\n" +
                      $"  \"fps\": {recordHz},\n" +
                      $"  \"image_size\": [{imageWidth}, {imageHeight}],\n" +
                      $"  \"state_dim\": {stateDim},\n" +
                      $"  \"action_dim\": 8,\n" +
                      $"  \"prompt\": \"{languagePrompt}\"\n" +
                      "}";
        File.WriteAllText(metaPath, json);
    }

    void OnDestroy()
    {
        if (wristRT != null) wristRT.Release();
        if (exteriorRT != null) exteriorRT.Release();
        if (exteriorRT_2 != null) exteriorRT_2.Release();
    }
}
