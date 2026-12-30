// Port of tvos-suite/design/materials/{Glass,GlassLighting,GlassSample,MenuBlur,Dither}.
// Source texels are physical pixels. Lens geometry and reflection widths are in DIPs.
cbuffer Lens : register(b0)
{
    float2 size;
    float2 extent;
    float2 inset;
    float scale;
    float light;
};
Texture2D<float4> image : register(t0);
Texture2D<float4> field : register(t1);
Texture2D<float4> desktop : register(t2);
SamplerState bilinear : register(s0);

struct Pixel { float4 position : SV_Position; float2 uv : TEXCOORD0; };
Pixel Vertex(uint index : SV_VertexID)
{
    Pixel p;
    p.uv = float2((index << 1) & 2, index & 2);
    p.position = float4(p.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return p;
}

// Skip shading and presentation when the local background is unchanged.
// An occlusion query counts only changed RGB pixels, ignoring desktop alpha.
void Compare(Pixel p)
{
    int3 at = int3(p.position.xy, 0);
    if (all(image.Load(at).rgb == field.Load(at).rgb)) discard;
}

// MenuBlur.buildKernel(14, 5.8), pairs combined by the linear sampler.
float3 blurMenu(float2 uv, float2 axis)
{
    const float offsets[] = {1.488854, 3.474013, 5.459217, 7.444493, 9.429865, 11.415359, 13.400998};
    const float weights[] = {.13423391, .11582209, .08881022, .06051673, .03664601, .01972032, .00943047};
    float3 c = image.SampleLevel(bilinear, uv, 0).rgb * .06964050;
    [unroll] for (int i = 0; i < 7; ++i)
    {
        float2 offset = axis * offsets[i];
        c += (image.SampleLevel(bilinear, uv + offset, 0).rgb +
              image.SampleLevel(bilinear, uv - offset, 0).rgb) * weights[i];
    }
    return c;
}

float4 Horizontal(Pixel p) : SV_Target
{
    return float4(blurMenu(p.uv, float2(2 * scale / extent.x, 0)), 1);
}

// The grid behind the Mac status capsule stays registered with the desktop.
// Only a narrow shoulder at the edge bends the ray toward the centre.
float4 Geometry(Pixel p) : SV_Target
{
    float2 centered = p.position.xy - size * .5;
    float r = size.y * .5;
    float2 delta = float2(centered.x - clamp(centered.x, r - size.x*.5, size.x*.5 - r), centered.y);
    float len = length(delta);
    float2 n = delta / max(.0001, len);
    float depth = (r - len) / scale;
    float t = saturate(depth / 13);
    float bend = 23 * scale * (1 - t) * (1 - t) / (1 + 1.4 * t);
    return float4((p.position.xy + inset - n * bend) / extent, depth, n.y);
}

float4 Material(Pixel p) : SV_Target
{
    float4 lens = field.Load(int3(p.position.xy, 0));
    float d = lens.z;
    // Integrate the circular silhouette over the pixel, including diagonals.
    float2 normal = float2(sqrt(saturate(1 - lens.w * lens.w)), abs(lens.w));
    float major = max(normal.x, normal.y), minor = min(normal.x, normal.y);
    float t = abs(d * scale);
    float tail = max(0, .5 * (major + minor) - t);
    float outside = t < .5 * (major - minor) ? .5 - t / major : tail * tail / max(1e-5, 2 * major * minor);
    float coverage = d >= 0 ? 1 - outside : outside;
    if (coverage <= 0) return 0;
    // Keep fine detail on the refracted ray. A broader, local low-pass sample
    // controls contrast. Never tint the whole lens from a single centre texel.
    float2 offset = .25 * scale / extent;
    float3 ray = .25 * (desktop.SampleLevel(bilinear, lens.xy + offset, 0).rgb +
                        desktop.SampleLevel(bilinear, lens.xy - offset, 0).rgb +
                        desktop.SampleLevel(bilinear, lens.xy + float2(offset.x,-offset.y), 0).rgb +
                        desktop.SampleLevel(bilinear, lens.xy - float2(offset.x,-offset.y), 0).rgb);
    float3 surround = blurMenu((p.position.xy + inset) / extent, float2(0, 2 * scale / extent.y));
    const float3 luma = float3(.213,.715,.072);
    float l = dot(ray, luma);
    float avg = dot(surround, luma);
    // Fitted to the neutral steps and moving black/white edge on the MacBook.
    float tone = .125 + l * (.98 - .385*l + .21*(avg-l));
    float3 col = tone + .84 * (ray - l);
    if (light > .5)
        col = ray + max(.025, .494 - .484 * avg - .09 * smoothstep(.58,.95,avg)) + .12 * (surround - avg);
    float top = pow(saturate(-lens.w), 3);
    float bottom = pow(saturate(lens.w), 3);
    float lip = 1 - smoothstep(.20, .98, d);
    float bevel = exp2(-max(d,0) * .78);
    // Fit the achromatic component of the Mac rim to black, 45% grey
    // and white. Derive chroma locally rather than baking in the blue
    // reflection from the reference desktop.
    float3 reflected = desktop.SampleLevel(bilinear, (p.position.xy + inset +
        float2(0, lens.w * 5 * scale)) / extent, 0).rgb;
    float3 tint = reflected - dot(reflected, luma);
    float3 upper = .43 + .35 * l + .07 * l * l + .32 * tint;
    float3 lower = .34 + .68 * l - .18 * l * l + .18 * tint;
    col += bevel * (.062 * top + .084 * bottom);
    col = lerp(col, upper, top * lip);
    col = lerp(col, lower, bottom * lip);
    col *= 1 - lip * (1 - top - bottom) * .41;
    col = saturate(col);
    float threshold = frac(52.9829189 * frac(dot(p.position.xy, float2(.06711056,.00583715))));
    return floor(float4(col,1) * coverage * 255 + threshold) / 255;
}

// A deterministic local backdrop for cloaked visual tests. No desktop access.
float4 Pattern(Pixel p) : SV_Target
{
    float2 uv = (p.position.xy - inset) / size;
    float3 c = lerp(float3(.035,.43,.68), float3(.68,.77,.91), .38 * uv.y + .25 * uv.x);
    return float4(c + float3(.35,.15,.06) * saturate(1 - abs(uv.x - .83 + uv.y * .06) * 11), 1);
}
