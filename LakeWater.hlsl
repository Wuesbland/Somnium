// fxc /T ps_2_0 /E main /Fo LakeWater.ps LakeWater.hlsl
sampler2D lake : register(s0);
float4 sourceRegion : register(c0); // Origin and size of the visible water in the original artwork.
float phase : register(c1);
float2 motion : register(c2); // Displacement of foreground light, then shore reflections.
float lightPhase : register(c3);

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 position = sourceRegion.xy + uv * sourceRegion.zw;
    float distance = max(0, position.y - 0.54);
    float shoreSpacing = position.y - 1.35 * distance * distance;
    float across = position.x - 0.58;
    float4 cycles = float4(shoreSpacing, shoreSpacing, position.y, position.y) * float4(43, 61, 8, 10)
        + position.x * float4(1.7, -5.3, 3.2, -5.1) + across * across * float4(-5.1, 7.4, 0, 0)
        + float4(phase, phase, lightPhase, lightPhase) * float4(-4, 7, 3, -2);
    float4 wave = 1 - abs(2 * frac(cycles) - 1);
    wave = 2 * wave * wave * (3 - 2 * wave) - 1;

    // The reflections break into short bands just below the shores.
    float shore = saturate((position.y - 0.546) * 34) * saturate((0.735 - position.y) * 15)
        * saturate(abs(position.x - 0.51) * 7.8 - 1.0) * (0.82 + 0.18 * wave.y) * motion.y;
    float2 reflection = float2(wave.x + 0.32 * wave.y, wave.y - 0.30 * wave.x) * float2(0.0034, 0.0025) * shore;

    // Move the existing light patterns along the foreground surface.
    float foreground = saturate((position.y - 0.715) * 7.5);
    foreground = foreground * foreground * (3 - 2 * foreground) * motion.x;
    float2 drift = float2(wave.z + 0.34 * wave.w, wave.w - 0.42 * wave.z) * float2(0.0085, 0.0055) * foreground;
    float2 edge = saturate(min(uv, 1 - uv) * float2(95, 40));
    return tex2D(lake, uv + (reflection + drift) * edge / sourceRegion.zw);
}
