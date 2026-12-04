namespace OmniToolbox.UI.Theme;

internal sealed unsafe partial class LiquidGlassRenderer
{
    private static readonly string ShaderSource = """
cbuffer LiquidGlassCB : register(b0)
{
    // xy：渲染目标尺寸；zw：玻璃矩形左上角。
    float4 ScreenRect;
    // xy：玻璃矩形右下角；zw：鼠标位置。
    float4 RectMouse;
    // x：圆角半径；y：折射距离；z：投影半径；w：边缘宽度。距离以像素计。
    float4 Shape;
    // x：时间；y：悬停量；z：辉光强度；w：辉光半径（像素）。
    float4 Animation;
    float4 GlowColor;
    // x：材质 ID；y：液态扭曲距离（像素）；z：着色强度；w：圆角掩码。
    float4 Material;
    float4 TintColor;
    // x：最终不透明度。
    float4 Extra;
};

Texture2D Backdrop : register(t0);
SamplerState LinearClamp : register(s0);

struct VSOut
{
    float4 Position : SV_Position;
    float2 UV : TEXCOORD0;
};

VSOut VSMain(uint vertexId : SV_VertexID)
{
    VSOut output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.UV = uv;
    output.Position = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return output;
}

float RoundedCornerRadius(float2 local)
{
    uint mask = (uint)round(Material.w);
    bool top = local.y < 0.0;
    bool left = local.x < 0.0;
    uint bit = top
        ? (left ? 0x01u : 0x02u)
        : (left ? 0x08u : 0x04u);
    return (mask & bit) != 0u ? Shape.x : 0.0;
}

float SdRoundedBox(float2 p, float2 halfSize, float radius)
{
    float2 q = abs(p) - halfSize + radius;
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - radius;
}

float LensProfile(float normalizedDepth)
{
    return 1.0 - 2.3 * pow(5.2 * 2.718281828, -6.9 * normalizedDepth - 0.7);
}

float4 PSMain(VSOut input) : SV_Target
{
    float2 pixel = input.Position.xy;
    float2 rectMin = ScreenRect.zw;
    float2 rectMax = RectMouse.xy;
    float2 size = max(rectMax - rectMin, 2.0);
    float2 centre = (rectMin + rectMax) * 0.5;
    float2 halfSize = size * 0.5;
    float2 local = pixel - centre;
    float radius = RoundedCornerRadius(local);

    float d = SdRoundedBox(local, halfSize, radius);
    float coverage = 1.0 - saturate(d + 0.5);
    if (coverage <= 0.001)
    {
        if (Shape.z <= 0.0)
            discard;

        float projectionRadius = Shape.z;
        float falloff = 1.0 - smoothstep(0.0, projectionRadius, max(d, 0.0));
        float shadowDistance = SdRoundedBox(
            local - float2(projectionRadius * 0.08, projectionRadius * 0.22), halfSize, radius);
        float shadowAlpha = (1.0 - smoothstep(0.0, projectionRadius * 0.35, max(shadowDistance, 0.0)))
                          * falloff * 0.10;
        float lightDepth = max(local.y - halfSize.y, 0.0) / projectionRadius;
        float lightWidth = max(halfSize.x * 0.85, projectionRadius);
        float lightAmount = exp(-pow(local.x / lightWidth, 2.0) - lightDepth * lightDepth * 4.0)
                          * falloff * smoothstep(0.35, 1.0, local.y / halfSize.y) * 0.26;
        // 透射光只提亮当前位置的背景，保留纹理并向外衰减。
        float2 backgroundPixel = clamp(pixel, 0.5, ScreenRect.xy - 0.5);
        float3 background = Backdrop.SampleLevel(LinearClamp, backgroundPixel / ScreenRect.xy, 0).rgb;
        float3 projectionColor = background * (1.0 - shadowAlpha);
        projectionColor += (1.0 - projectionColor) * TintColor.rgb * lightAmount;
        return float4(saturate(projectionColor), saturate(Extra.x));
    }

    const float normalStep = 1.25;
    float dx = SdRoundedBox(local + float2(normalStep, 0.0), halfSize, radius)
             - SdRoundedBox(local - float2(normalStep, 0.0), halfSize, radius);
    float dy = SdRoundedBox(local + float2(0.0, normalStep), halfSize, radius)
             - SdRoundedBox(local - float2(0.0, normalStep), halfSize, radius);
    float2 normal = normalize(float2(dx, dy) + 0.00001);

    float minHalfSize = max(min(halfSize.x, halfSize.y), 1.0);
    float innerDepth = saturate(-d / minHalfSize);
    float edgeWidth = min(Shape.w, max(4.0, minHalfSize * 0.55));
    float edge = saturate(1.0 - smoothstep(0.0, edgeWidth, -d));
    float edgeCurve = edge * edge * (3.0 - 2.0 * edge);

    float materialAmount = saturate(Material.x / 3.0);
    float selected = step(2.5, Material.x);
    float bevelWidth = clamp(minHalfSize * lerp(0.10, 0.28, materialAmount), 4.0, 20.0);
    float bevel = saturate(1.0 - smoothstep(0.0, bevelWidth, -d));
    float bevelSlope = bevel * bevel;
    float3 surfaceNormal = normalize(float3(normal * bevelSlope * 2.1, 1.0));
    float fresnel = pow(saturate(1.0 - surfaceNormal.z), 1.7);
    float2 lightDirection = normalize(float2(-0.72, -0.69));
    float faceSheen = pow(saturate(0.55 + 0.30 * dot(local / halfSize, lightDirection)), 1.5);

    float lensScale = pow(max(LensProfile(innerDepth), 0.001), 1.18) * lerp(1.0, 0.985, selected);
    float2 lensPixel = centre + local * lensScale;
    float2 wave = float2(
        sin(pixel.y * 0.018 + Animation.x * 0.72) + 0.45 * sin(pixel.y * 0.041 - Animation.x * 0.43),
        cos(pixel.x * 0.016 + Animation.x * 0.61) + 0.45 * cos(pixel.x * 0.037 + Animation.x * 0.39));
    // 半像素内缩同时约束折射、反射和双线性取样，避免取入相邻控件的亮边。
    float2 sampleMin = clamp(rectMin + 0.5, 0.5, ScreenRect.xy - 0.5);
    float2 sampleMax = max(sampleMin, clamp(rectMax - 0.5, 0.5, ScreenRect.xy - 0.5));
    float2 samplePixel = clamp(
        lensPixel + normal * edgeCurve * Shape.y + wave * Material.y * (0.18 + 0.82 * edge),
        sampleMin, sampleMax);
    float2 sampleUV = samplePixel / ScreenRect.xy;

    float3 glass = Backdrop.SampleLevel(LinearClamp, sampleUV, 0).rgb;
    float2 reflectedPixel = clamp(centre + reflect(local, normal) * 0.96, sampleMin, sampleMax);
    float3 reflected = Backdrop.SampleLevel(LinearClamp, saturate(reflectedPixel / ScreenRect.xy), 0).rgb;
    float reflectionWeight = fresnel * lerp(0.32, 0.62, selected)
                           + selected * faceSheen * bevel * 0.14 + bevel * edgeCurve * 0.03;
    glass = lerp(glass, reflected, reflectionWeight);
    glass = lerp(glass, TintColor.rgb, saturate(Material.z * TintColor.a));
    float reflectionBand = exp(-pow(local.y / halfSize.y + 0.48 + local.x / halfSize.x * 0.14, 2.0) * 18.0);
    float faceLight = selected * (0.035 + 0.10 * faceSheen + reflectionBand * 0.055);
    glass += (1.0 - glass) * GlowColor.rgb * faceLight;

    float2 mouseDelta = pixel - RectMouse.zw;
    float glowRadius = max(Animation.w, 1.0);
    float mouseGlow = exp(-dot(mouseDelta, mouseDelta) / (glowRadius * glowRadius));
    glass += GlowColor.rgb * mouseGlow * Animation.y * Animation.z * (0.10 + 0.90 * edge);

    float directional = 0.5 + 0.5 * dot(normal, lightDirection);
    float3 lightVector = normalize(float3(lightDirection * 0.9, 0.78));
    float3 halfVector = normalize(lightVector + float3(0.0, 0.0, 1.0));
    float specular = pow(saturate(dot(surfaceNormal, halfVector)), 30.0)
                   * bevel * lerp(0.08, 0.16, materialAmount);
    float fresnelLip = fresnel * lerp(0.12, 0.22, directional) * (1.0 + selected * 0.25);
    float sheenField = pow(saturate(0.5 + 0.5 * dot(local / halfSize, lightDirection)), 3.0);
    float sheen = sheenField * bevel * lerp(0.018, 0.045, materialAmount);
    float innerShadow = fresnel * saturate(-dot(normal, lightDirection))
                      * lerp(0.045, 0.10, materialAmount);
    glass += (fresnelLip + specular + sheen).xxx;
    float lowerLip = exp(-pow(max(-d, 0.0) / max(1.0, bevelWidth * 0.16), 2.0));
    float lowerReflection = selected * pow(saturate(normal.y), 2.0)
                          * lowerLip * 0.065;
    glass += TintColor.rgb * lowerReflection;
    glass -= innerShadow.xxx;

    return float4(saturate(glass), coverage * saturate(Extra.x));
}
""";
}
