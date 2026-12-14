using System.Collections;
using UnityEngine;

public class MedicalApplicationEpisodeManager : MonoBehaviour
{
    [Header("Scene References")]
    public Transform ikTarget;                  // The target GameObject driven by OpenIK
    public Transform endEffectorTCP;            // fr3_hand_tcp on the real physics fr3
    public SurgicalTaskSelector taskSelector;   // Drag your SurgicalTaskSelector here
    //public DataLogger dataLogger;             // Refer to Data Logger

    [Header("Gripper Articulation Drives (Real FR3)")]
    public ArticulationBody leftFinger;         // fr3_leftfinger
    public ArticulationBody rightFinger;        // fr3_rightfinger
    public float fingerOpenTarget = 0.04f;
    public bool attachBallOnGrasp = true;

    [Header("Workspace & Trajectory Settings")]
    public Vector3 homeHoverPos = new Vector3(0.0f, 0.42f, 0.48f);
    public float preGraspHeight = 0.14f;
    public float liftHeight = 0.18f;
    public float placeHeightOffset = 0.085f;
    public float moveSpeed = 0.35f;
    public int totalEpisodes = 100;

    [Header("Runtime Status (Read-Only)")]
    public int currentEpisode = 0;
    public int successfulEpisodes = 0;
    public string currentStage = "Initializing";

    // Active targets assigned by SurgicalTaskSelector each episode
    private Rigidbody ballRigidbody;
    private Transform dropperPlatform;
    private float ballRestY;
    private float fingerClosedTarget;

    private Quaternion topDownRotation = Quaternion.Euler(180f, 0f, 0f);

    void Start()
    {
        if (taskSelector != null)
            taskSelector.InitializeRestHeights();

        StartCoroutine(RunEpisodeLoop());
    }

    IEnumerator RunEpisodeLoop()
    {
        currentStage = "Initial Settle";
        ikTarget.rotation = topDownRotation;
        ikTarget.position = homeHoverPos;
        SetGripper(fingerOpenTarget);
        yield return new WaitForSeconds(2.0f);

        while (currentEpisode < totalEpisodes)
        {
            currentEpisode++;

            // 1. Ask SurgicalTaskSelector to randomize 5 tools & assign target tool + tray
            currentStage = "Reset & Spawn";
            taskSelector.PrepareNextEpisode();
            ballRigidbody = taskSelector.selectedInstrument.rb;
            ballRestY = taskSelector.selectedInstrument.restY;
            fingerClosedTarget = taskSelector.selectedInstrument.fingerClosedTarget;
            dropperPlatform = taskSelector.destinationTray;

            SetGripper(fingerOpenTarget);
            yield return MoveTargetTo(homeHoverPos, 0.015f);
            yield return new WaitForSeconds(0.25f);

            // Start the recording
            //if (dataLogger != null) dataLogger.BeginEpisode();

            // 2. Pre-Grasp (Hover directly above the selected instrument)
            currentStage = "Pre-Grasp";
            Vector3 ballPos = ballRigidbody.transform.position;
            Vector3 preGraspPos = new Vector3(ballPos.x, ballRestY + preGraspHeight, ballPos.z);
            yield return MoveTargetTo(preGraspPos, 0.01f);

            // 3. Descend onto the Instrument
            currentStage = "Descend";
            Vector3 graspPos = new Vector3(ballPos.x, ballRestY, ballPos.z);
            yield return MoveTargetTo(graspPos, 0.008f);
            yield return new WaitForSeconds(0.15f);

            // 4. Close Gripper & Grasp
            currentStage = "Grasp";
            SetGripper(fingerClosedTarget);
            yield return new WaitForSeconds(0.35f);

            float graspError = Vector3.Distance(endEffectorTCP.position, ballRigidbody.position);
            if (attachBallOnGrasp && graspError < 0.05f)
            {
                ballRigidbody.isKinematic = true;
                ballRigidbody.transform.SetParent(endEffectorTCP);
                ballRigidbody.transform.localPosition = Vector3.zero;
            }
            else if (graspError >= 0.05f)
            {
                Debug.LogWarning($"[Episode {currentEpisode}] Missed grasp! TCP error = {graspError:F3}m at pos {ballRigidbody.position}");
            }

            // 5. Lift Straight Up
            currentStage = "Lift";
            Vector3 liftPos = new Vector3(graspPos.x, ballRestY + liftHeight, graspPos.z);
            yield return MoveTargetTo(liftPos, 0.015f);

            // 6. Transport Above Destination Tray
            currentStage = "Transport";
            Vector3 abovePlatformPos = new Vector3(
                dropperPlatform.position.x,
                dropperPlatform.position.y + liftHeight,
                dropperPlatform.position.z
            );
            yield return MoveTargetTo(abovePlatformPos, 0.015f);

            // 7. Lower to Release Height
            currentStage = "Lower to Place";
            Vector3 placePos = new Vector3(
                dropperPlatform.position.x,
                dropperPlatform.position.y + placeHeightOffset,
                dropperPlatform.position.z
            );
            yield return MoveTargetTo(placePos, 0.01f);

            // 8. Open Gripper & Release Instrument
            currentStage = "Release";
            if (attachBallOnGrasp)
            {
                ballRigidbody.transform.SetParent(null);
                ballRigidbody.isKinematic = false;
            }
            SetGripper(fingerOpenTarget);
            yield return new WaitForSeconds(0.4f);

            // 9. Retreat Upward & Evaluate Success
            currentStage = "Retreat & Check";
            yield return MoveTargetTo(abovePlatformPos, 0.02f);
            yield return new WaitForSeconds(0.3f);

            bool success = CheckPlacementSuccess();
            //if (dataLogger != null) dataLogger.EndEpisode(success);

            if (success)
            {
                successfulEpisodes++;
                Debug.Log($"[Episode {currentEpisode}/{totalEpisodes}] SUCCESS ({taskSelector.selectedInstrument.toolName}) (Total: {successfulEpisodes})");
            }
            else
            {
                Debug.LogWarning($"[Episode {currentEpisode}/{totalEpisodes}] FAILED - {taskSelector.selectedInstrument.toolName} missed tray.");
            }
        }

        currentStage = "Completed";
    }

    IEnumerator MoveTargetTo(Vector3 destination, float arrivalThreshold)
    {
        ikTarget.rotation = topDownRotation;
        while (Vector3.Distance(ikTarget.position, destination) > arrivalThreshold)
        {
            ikTarget.position = Vector3.MoveTowards(
                ikTarget.position,
                destination,
                moveSpeed * Time.fixedDeltaTime
            );
            yield return new WaitForFixedUpdate();
        }
        ikTarget.position = destination;

        // Wait up to 1.5s for the real physics gripper (endEffectorTCP) to actually reach destination
        float timeout = 1.5f;
        while (Vector3.Distance(endEffectorTCP.position, destination) > 0.015f && timeout > 0f)
        {
            timeout -= Time.fixedDeltaTime;
            yield return new WaitForFixedUpdate();
        }
    }

    void SetGripper(float targetPos)
    {
        if (leftFinger != null)
        {
            var leftDrive = leftFinger.xDrive;
            leftDrive.target = targetPos;
            leftFinger.xDrive = leftDrive;
        }
        if (rightFinger != null)
        {
            var rightDrive = rightFinger.xDrive;
            rightDrive.target = targetPos;
            rightFinger.xDrive = rightDrive;
        }
    }

    bool CheckPlacementSuccess()
    {
        Vector3 b = ballRigidbody.transform.position;
        Vector3 p = dropperPlatform.position;
        float horizontalDist = Vector2.Distance(new Vector2(b.x, b.z), new Vector2(p.x, p.z));
        return horizontalDist < 0.14f && b.y >= p.y - 0.02f;
    }
}
