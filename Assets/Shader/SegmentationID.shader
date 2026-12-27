Shader "Hidden/SegmentationID"
{
    Properties
    {
        [PerRendererData] _ClassID("Class ID", Float) = 0
    }
        SubShader
    {
        Lighting Off
        Fog { Mode Off }
        ZWrite On
        Cull Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float _ClassID;

            struct appdata { float4 vertex : POSITION; };
            struct v2f { float4 vertex : SV_POSITION; };

            v2f vert(appdata v)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                // For values close to black pixels.
                float val = _ClassID / 255.0;
                #ifndef UNITY_COLORSPACE_GAMMA
                    val = GammaToLinearSpaceExact(val);
                #endif
                return fixed4(val, val, val, 1.0);

                // more colourful pixels.
                //int id = (int)round(_ClassID);
                //fixed3 col = fixed3(0, 0, 0); // 0: Background (Black)

                //if (id == 1) col = fixed3(1.0, 0.0, 0.0); // 1: scalpel (Red)
                //else if (id == 2) col = fixed3(0.0, 1.0, 0.0); // 2: tweezers (Green)
                //else if (id == 3) col = fixed3(0.0, 0.4, 1.0); // 3: needle_holder (Blue)
                //else if (id == 4) col = fixed3(1.0, 1.0, 0.0); // 4: langenbeck_retractor (Yellow)
                //else if (id == 5) col = fixed3(1.0, 0.0, 1.0); // 5: clamp (Magenta)
                //else if (id == 6) col = fixed3(0.0, 1.0, 1.0); // 6: transfer_tray (Cyan)
                //else if (id == 7) col = fixed3(1.0, 0.5, 0.0); // 7: Left mayo (Orange)
                //else if (id == 8) col = fixed3(0.5, 0.0, 1.0); // 8: Right mayo (purple)
                //return fixed4(col, 1.0);
            }
            ENDCG
        }
    }
}
