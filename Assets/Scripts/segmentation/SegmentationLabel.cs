using UnityEngine;

public class SegmentationLabel : MonoBehaviour
{
    [Range(1, 8)]
    public int classId = 1; // 1:scalpel, 2:tweezers, 3:needle_holder, 4:langenbeck, 5:clamp, 6:tray, 7:mayo stand

    void Awake() => ApplyLabel();
    void OnEnable() => ApplyLabel();

    public void ApplyLabel()
    {
        var propBlock = new MaterialPropertyBlock();
        propBlock.SetFloat("_ClassID", classId);
        foreach (var r in GetComponentsInChildren<Renderer>(true))
        {
            for (int m = 0; m < r.sharedMaterials.Length; m++)
            {
                r.SetPropertyBlock(propBlock, m);
            }
        }
    }
}
