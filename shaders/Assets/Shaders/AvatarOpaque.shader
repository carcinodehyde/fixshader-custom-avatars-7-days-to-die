// Deferred-capable replacement for forward-only avatar shaders (VRM/MToon,
// Unlit/*, Mobile/*, ...) in games that render through Unity's deferred path.
//
// The whole point is the DEFERRED pass. A shader without one never writes into
// the G-buffer, so the game's sun, shadows and dynamic lights never touch it
// and the model renders flat no matter how the scene is lit. The surface
// shader below generates that pass; everything else here exists to preserve
// what the original material looked like.
//
//   _Cull         - carried from the source material. VRM/MMD avatars are
//                   routinely authored double-sided (_CullMode 0); stock
//                   Standard is back-face culled and would hole hair,
//                   scarves and skirts.
//   OUTLINE pass  - inverted hull, and it must be tagged Deferred, not
//                   ForwardBase: in the deferred path Unity skips forward
//                   passes on geometry that has a deferred pass, so a
//                   ForwardBase outline silently never draws.
//                   Set _OutlineWidth to 0 to disable it.
Shader "FixShader/AvatarOpaque"
{
    Properties
    {
        _Color("Color", Color) = (1,1,1,1)
        _MainTex("Albedo (RGB) Alpha (A)", 2D) = "white" {}
        _Cutoff("Alpha Cutoff", Range(0,1)) = 0.5
        _Glossiness("Smoothness", Range(0,1)) = 0.1
        _Metallic("Metallic", Range(0,1)) = 0.0
        _EmissionColor("Emission Color", Color) = (0,0,0,1)
        _FlatLift("Flat Shade Lift", Range(0,1)) = 0.25
        _OutlineWidth("Outline Width", Range(0,0.02)) = 0.0015
        _OutlineColor("Outline Color", Color) = (0.25,0.22,0.22,1)
        [Enum(UnityEngine.Rendering.CullMode)] _Cull("Cull Mode", Float) = 0
    }

    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" "Queue" = "AlphaTest" }
        LOD 200

        // ---------------------------------------------------------------
        // Outline: inverted hull written straight into the G-buffer.
        // Albedo and specular are black and the colour is emitted, so the
        // outline reads as a constant colour instead of being re-lit.
        // ---------------------------------------------------------------
        Pass
        {
            Name "OUTLINE_DEFERRED"
            Tags { "LightMode" = "Deferred" }
            Cull Front
            ZWrite On
            ZTest LEqual
            // Deliberately no Stencil block: Unity's own generated DEFERRED
            // pass leaves stencil at default and the pipeline marks G-buffer
            // pixels itself. Setting Ref 128 here would override that.

            CGPROGRAM
            #pragma vertex vertOutline
            #pragma fragment fragOutline
            #pragma target 3.0
            #pragma exclude_renderers nomrt
            #pragma multi_compile ___ UNITY_HDR_ON
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float  _OutlineWidth;
            float  _Cutoff;
            fixed4 _OutlineColor;

            struct appdata_o { float4 vertex : POSITION; float3 normal : NORMAL; float2 uv : TEXCOORD0; };
            struct v2f_o     { float4 pos : SV_POSITION; float3 wnormal : TEXCOORD0; float2 uv : TEXCOORD1; };

            v2f_o vertOutline(appdata_o v)
            {
                v2f_o o;
                float3 wpos = mul(unity_ObjectToWorld, v.vertex).xyz;
                float3 wnrm = UnityObjectToWorldNormal(v.normal);
                // Scale with view distance so the outline holds a roughly
                // constant on-screen width, the way MToon's screen-coordinate
                // outline mode did.
                float dist = distance(wpos, _WorldSpaceCameraPos);
                wpos += wnrm * _OutlineWidth * dist;
                o.pos = mul(UNITY_MATRIX_VP, float4(wpos, 1.0));
                o.wnormal = wnrm;
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                return o;
            }

            void fragOutline(v2f_o i,
                out half4 outGBuffer0 : SV_Target0,
                out half4 outGBuffer1 : SV_Target1,
                out half4 outGBuffer2 : SV_Target2,
                out half4 outEmission : SV_Target3)
            {
                clip(_OutlineWidth - 1e-6);                            // width 0 disables it
                // Alpha-test the hull too, otherwise hair cards and other
                // cutout geometry get a solid silhouette around their
                // transparent regions.
                clip(tex2D(_MainTex, i.uv).a - _Cutoff);
                outGBuffer0 = half4(0, 0, 0, 1);                       // albedo.rgb, occlusion
                outGBuffer1 = half4(0, 0, 0, 0);                       // specular.rgb, smoothness
                outGBuffer2 = half4(normalize(i.wnormal) * 0.5 + 0.5, 1);
                half3 c = _OutlineColor.rgb;
                #ifndef UNITY_HDR_ON
                    c = exp2(-c);
                #endif
                outEmission = half4(c, 1);
            }
            ENDCG
        }

        // ---------------------------------------------------------------
        // Body: Standard lit, alpha-tested, cull mode from the material.
        // ---------------------------------------------------------------
        Cull [_Cull]

        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows addshadow alphatest:_Cutoff
        #pragma target 3.0

        sampler2D _MainTex;
        half   _Glossiness;
        half   _Metallic;
        half   _FlatLift;
        fixed4 _Color;
        fixed4 _EmissionColor;

        struct Input { float2 uv_MainTex; };

        void surf(Input IN, inout SurfaceOutputStandard o)
        {
            fixed4 c = tex2D(_MainTex, IN.uv_MainTex) * _Color;
            o.Albedo     = c.rgb;
            o.Metallic   = _Metallic;
            o.Smoothness = _Glossiness;
            // Toon shaders keep shadowed areas coloured and low-contrast; plain
            // PBR lets them fall toward black, which is what reads as "muted"
            // next to the MToon original. Emitting a fraction of the albedo
            // restores that flat, high-key look while leaving the surface fully
            // responsive to real lights. Raise for flatter, drop to 0 for
            // straight PBR.
            o.Emission   = _EmissionColor.rgb + c.rgb * _FlatLift;
            o.Alpha      = c.a;
        }
        ENDCG
    }
    FallBack Off
}
