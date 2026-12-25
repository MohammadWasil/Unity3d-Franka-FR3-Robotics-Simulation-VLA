using System.Collections.Generic;
using UnityEngine;

public class SurgicalTaskSelector : MonoBehaviour
{
    [System.Serializable]
    public class InstrumentConfig
    {
        public string toolName;                     // "tweezer", "needle", "langenbeck", "roux", "scalpel"
        public Rigidbody rb;
        public float fingerClosedTarget;
        [HideInInspector] public float restY;
        [HideInInspector] public float restZ;
        [HideInInspector] public Quaternion initialRotation;
    }

    [Header("Instruments & Workspace")]
    public List<InstrumentConfig> instruments = new List<InstrumentConfig>();
    public Transform spawnAreaBox;              // Supply table spawn cube
    public Transform destinationTray;           // Single Metal Tray Transform

    [Header("Gripper Auto-Width Settings")]
    public float fingerOpenTarget = 0.04f;      // Max single-finger opening (0.04m = 8cm total)
    public float pinchMargin = 0.001f;          // Slight squeeze (1mm) so fingers hold firmly

    [Header("1D Row Spawn Rules (X-Axis Only)")]
    public float minToolSpacing = 0.055f;       // Guaranteed minimum center-to-center distance (m)
    public float edgeMargin = 0.03f;            // Padding from left/right edges of spawnAreaBox

    [Header("Selected for Current Episode (Read-Only)")]
    public InstrumentConfig selectedInstrument;
    public string currentPrompt;

    private bool initialized = false;

    public void InitializeRestHeights()
    {
        if (initialized) return;
        foreach (var item in instruments)
        {
            if (item.rb != null)
            {
                item.restY = item.rb.transform.position.y;
                item.restZ = item.rb.transform.position.z;
                item.initialRotation = item.rb.transform.rotation;

                BoxCollider box = item.rb.GetComponentInChildren<BoxCollider>();
                if (box != null)
                {
                    // World-space width across the X-axis
                    float worldWidthX = Mathf.Abs(box.size.x * box.transform.lossyScale.x);
                    float halfWidth = (worldWidthX * 0.5f) - pinchMargin;
                    item.fingerClosedTarget = Mathf.Clamp(halfWidth, 0.001f, fingerOpenTarget);
                }
                else
                {
                    Debug.LogWarning($"[SurgicalTaskSelector] No BoxCollider found on {item.toolName}, defaulting fingerClosedTarget to 0.01f");
                    item.fingerClosedTarget = 0.01f;
                }
            }
        }
        initialized = true;
    }

    public void PrepareNextEpisode()
    {
        InitializeRestHeights();

        int count = instruments.Count;
        if (count == 0) return;

        // 1. Reset all instruments (without touching rotation)
        foreach (var item in instruments)
        {
            item.rb.transform.SetParent(null);
            if (!item.rb.isKinematic)
            {
                item.rb.velocity = Vector3.zero;
                item.rb.angularVelocity = Vector3.zero;
            }
            item.rb.isKinematic = true;
            item.rb.transform.rotation = item.initialRotation;
        }

        // 2. Randomly pick 1 target instrument
        int chosenIndex = Random.Range(0, count);
        selectedInstrument = instruments[chosenIndex];
        
        currentPrompt = $"Pick up the {selectedInstrument.toolName} and place it on the tray";

        // 3. Shuffle lane order so tools appear in different left-to-right orders every episode
        List<int> laneOrder = new List<int>();
        for (int i = 0; i < count; i++) laneOrder.Add(i);
        for (int i = laneOrder.Count - 1; i > 0; i--)
        {
            int j = Random.Range(0, i + 1);
            int tmp = laneOrder[i];
            laneOrder[i] = laneOrder[j];
            laneOrder[j] = tmp;
        }

        // 4. Compute usable width in meters and divide into equal lanes with guaranteed minToolSpacing
        float boxWorldWidth = spawnAreaBox.lossyScale.x;
        float usableWidth = Mathf.Max(0.05f, boxWorldWidth - 2f * edgeMargin);
        float laneWidth = usableWidth / count;

        // Safe random jitter within each lane so neighbors can NEVER come closer than minToolSpacing
        float maxJitter = Mathf.Max(0f, (laneWidth - minToolSpacing) * 0.5f);

        for (int i = 0; i < count; i++)
        {
            int lane = laneOrder[i];

            float laneCenterMeters = -usableWidth * 0.5f + laneWidth * (lane + 0.5f);
            float jitterMeters = Random.Range(-maxJitter, maxJitter);
            float localX = (laneCenterMeters + jitterMeters) / boxWorldWidth;

            Vector3 worldPoint = spawnAreaBox.TransformPoint(new Vector3(localX, 0f, 0f));
            instruments[i].rb.transform.position = new Vector3(
                worldPoint.x,
                instruments[i].restY,
                instruments[i].restZ
            );
        }
    }

    private void Start()
    {
        PrepareNextEpisode();
    }
}
