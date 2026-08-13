// Companion to AvatarOpaque for genuinely alpha-blended materials
// (MToon _BlendMode 2/3, Standard _Mode 2/3, queue >= 3000).
//
// Alpha-blended geometry can never go through the deferred G-buffer -- that is
// true of Unity's own Standard shader too, and is why this one is forward-lit
// by design rather than by oversight. It still reacts to the scene's main
// light and ambient, which is all a translucent overlay needs.
//
// No outline pass: an inverted hull behind a translucent surface reads as a
// dark halo rather than a line.
Shader "FixShader/AvatarTransparent"
{
    Properties
    {
        _Color("Color", Color) = (1,1,1,1)
        _MainTex("Albedo (RGB) Alpha (A)", 2D) = "white" {}
        _Glossiness("Smoothness", Range(0,1)) = 0.1
        _Metallic("Metallic", Range(0,1)) = 0.0
        _EmissionColor("Emission Color", Color) = (0,0,0,1)
        _FlatLift("Flat Shade Lift", Range(0,1)) = 0.25
        [Enum(UnityEngine.Rendering.CullMode)] _Cull("Cull Mode", Float) = 0
    }

    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent" }
        LOD 200

        Cull [_Cull]
        ZWrite Off

        CGPROGRAM
        #pragma surface surf Standard alpha:fade fullforwardshadows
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
            o.Emission   = _EmissionColor.rgb + c.rgb * _FlatLift;
            o.Alpha      = c.a;
        }
        ENDCG
    }
    FallBack Off
}
