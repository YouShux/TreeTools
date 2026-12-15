using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Plugin;
using OmniToolbox.Config;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

// 泛型指针引用的 COM 释放方法保留原始 IL，其余渲染逻辑按项目配置保护。
[assembly: System.Reflection.Obfuscation(Feature = "rule: (-all) where (class) (namespace=OmniToolbox.UI.Theme; types=LiquidGlassRenderer) (methods=Release)")]

namespace OmniToolbox.UI.Theme;

internal sealed unsafe partial class LiquidGlassRenderer : IDisposable
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly Stack<RenderBatch>      availableCallbackBatches = [];
    private readonly Dictionary<nint, RenderTargetMetadata> renderTargetMetadata = [];
    private int metadataFrame = -1;
    private int queuedCallbacks;

    private ID3D11Device*             device;
    private ID3D11DeviceContext*      context;
    private ID3D11VertexShader*       vertexShader;
    private ID3D11PixelShader*        pixelShader;
    private ID3D11Buffer*             constantBuffer;
    private ID3D11SamplerState*       sampler;
    private ID3D11BlendState*         blendState;
    private ID3D11RasterizerState*    rasterizerState;
    private ID3D11DepthStencilState*  depthStencilState;
    private ID3D11Texture2D*          captureTexture;
    private ID3D11ShaderResourceView* captureSrv;

    private nint        initializedDevice;
    private uint        captureWidth;
    private uint        captureHeight;
    private DXGI_FORMAT captureFormat;
    private uint        captureSampleCount;
    private uint        captureSampleQuality;
    private int         frame                = -1;
    private int         renderGeneration;
    private float       time;
    private bool        initialized;
    private bool        initializationFailed;
    private bool        renderFailed;
    private bool        disposed;

    internal LiquidGlassRenderer(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
    }

    private bool IsReady => initialized && !initializationFailed && !renderFailed;

    internal bool DrawPanel
    (
        ImDrawListPtr       drawList,
        Vector2             min,
        Vector2             max,
        float               radius,
        float               opacity,
        ImDrawFlags         corners,
        LiquidGlassMaterial material,
        float               refraction,
        float               glow,
        float               deltaTime,
        UIMotionMode        motionMode,
        float               hoverAmount
    )
    {
        if (disposed || opacity <= 0f ||
            max.X <= min.X || max.Y <= min.Y || !EnsureInitialized())
        {
            return false;
        }

        PrepareFrame(deltaTime, motionMode);
        var framebufferScale = ResolveFramebufferScale();
        var cornerMask = GetCornerMask(corners);
        var primitive = CreatePrimitive(
            min,
            max,
            drawList.GetClipRectMin(),
            drawList.GetClipRectMax(),
            framebufferScale,
            radius,
            opacity * ImGui.GetStyle().Alpha,
            cornerMask,
            material,
            refraction,
            glow,
            motionMode,
            hoverAmount,
            time);
        QueueRenderCallback(drawList, primitive);
        return true;
    }

    internal void Prewarm() => EnsureInitialized();

    private bool EnsureInitialized()
    {
        if (disposed)
        {
            return false;
        }

        var deviceHandle = this.pluginInterface.UiBuilder.DeviceHandle;
        if (deviceHandle == 0)
        {
            return false;
        }

        if (initialized && initializedDevice != deviceHandle)
        {
            renderGeneration++;
            ReleaseGraphicsResources();
            initializationFailed = false;
            renderFailed         = false;
        }

        if (initialized)
        {
            return !renderFailed;
        }

        if (initializationFailed)
        {
            return false;
        }

        try
        {
            device = (ID3D11Device*)deviceHandle;
            device->AddRef();
            ID3D11DeviceContext* immediateContext = null;
            device->GetImmediateContext(&immediateContext);
            context = immediateContext;

            using var vertexBytecode = CompileShader(ShaderSource, "VSMain", "vs_5_0");
            using var pixelBytecode = CompileShader(ShaderSource, "PSMain", "ps_5_0");
            ID3D11VertexShader* createdVertexShader = null;
            ID3D11PixelShader* createdPixelShader = null;
            ThrowIfFailed(device->CreateVertexShader(
                vertexBytecode.Pointer,
                vertexBytecode.Size,
                null,
                &createdVertexShader));
            vertexShader = createdVertexShader;
            ThrowIfFailed(device->CreatePixelShader(
                pixelBytecode.Pointer,
                pixelBytecode.Size,
                null,
                &createdPixelShader));
            pixelShader = createdPixelShader;

            var constantBufferDescription = new D3D11_BUFFER_DESC(
                (uint)sizeof(LiquidGlassConstants),
                (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
                D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE);
            ID3D11Buffer* createdConstantBuffer = null;
            ThrowIfFailed(device->CreateBuffer(
                &constantBufferDescription,
                null,
                &createdConstantBuffer));
            this.constantBuffer = createdConstantBuffer;

            var samplerDescription = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
                MaxLOD = float.MaxValue
            };
            ID3D11SamplerState* createdSampler = null;
            ThrowIfFailed(device->CreateSamplerState(&samplerDescription, &createdSampler));
            this.sampler = createdSampler;

            var blendDescription = new D3D11_BLEND_DESC
            {
                RenderTarget =
                {
                    e0 =
                    {
                        BlendEnable = true,
                        SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
                        DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
                        BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                        SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
                        DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
                        BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL
                    }
                }
            };
            ID3D11BlendState* createdBlendState = null;
            ThrowIfFailed(device->CreateBlendState(&blendDescription, &createdBlendState));
            blendState = createdBlendState;

            var rasterizerDescription = new D3D11_RASTERIZER_DESC
            {
                FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
                CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
                ScissorEnable = true,
                DepthClipEnable = true
            };
            ID3D11RasterizerState* createdRasterizerState = null;
            ThrowIfFailed(device->CreateRasterizerState(
                &rasterizerDescription,
                &createdRasterizerState));
            rasterizerState = createdRasterizerState;

            var depthStencilDescription = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = false,
                StencilEnable = false,
                DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS
            };
            ID3D11DepthStencilState* createdDepthStencilState = null;
            ThrowIfFailed(device->CreateDepthStencilState(
                &depthStencilDescription,
                &createdDepthStencilState));
            depthStencilState = createdDepthStencilState;

            initializedDevice = deviceHandle;
            initialized       = true;
            return true;
        }
        catch (Exception)
        {
            initializationFailed = true;
            ReleaseGraphicsResources();
            return false;
        }
    }

    internal void TrimIdleCapture()
    {
        if (disposed || captureTexture is null || queuedCallbacks > 0 || frame < 0)
        {
            return;
        }

        if (ImGui.GetFrameCount() - frame <= IDLE_CAPTURE_RELEASE_FRAMES)
        {
            return;
        }

        Release(ref captureSrv);
        Release(ref captureTexture);
        captureWidth  = 0;
        captureHeight = 0;
    }

    internal void Reset()
    {
        if (disposed)
        {
            return;
        }

        renderGeneration++;
        ReleaseAvailableCallbackBatches();
        ReleaseGraphicsResources();
        initializationFailed = false;
        renderFailed         = false;
        frame                = -1;
        time                 = 0f;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        renderGeneration++;
        ReleaseAvailableCallbackBatches();
        ReleaseGraphicsResources();
    }

    private void PrepareFrame
    (
        float        deltaTime,
        UIMotionMode motionMode
    )
    {
        var currentFrame = ImGui.GetFrameCount();
        if (currentFrame == frame)
        {
            return;
        }

        frame = currentFrame;
        if (motionMode != UIMotionMode.Off)
        {
            time += Math.Clamp(deltaTime, 0f, 0.1f);
        }
    }

    private void QueueRenderCallback
    (
        ImDrawListPtr        drawList,
        LiquidGlassPrimitive primitive
    )
    {
        if (!availableCallbackBatches.TryPop(out var batch))
            batch = new(this);
        batch.Primitive = primitive;
        batch.Generation = renderGeneration;
        batch.Frame = frame;
        queuedCallbacks++;
        ImGui.AddCallback(
            drawList,
            (delegate*<ImDrawListPtr, ImDrawCmdPtr, void>)(nint)(delegate* unmanaged<ImDrawListPtr, ImDrawCmdPtr, void>)&RenderCallback,
            (void*)GCHandle.ToIntPtr(batch.Handle));
        ImGui.AddCallback(drawList, ImDrawCallbackEnum.ResetRenderState);
    }

    [UnmanagedCallersOnly]
    private static void RenderCallback
    (
        ImDrawListPtr drawList,
        ImDrawCmdPtr  command
    )
    {
        RenderBatch? batch = null;
        try
        {
            var handle = GCHandle.FromIntPtr((nint)command.UserCallbackData);
            batch = handle.Target as RenderBatch;
            if (batch is not null && !batch.Renderer.disposed && batch.Generation == batch.Renderer.renderGeneration)
            {
                batch.Renderer.RenderPrimitive(batch.Primitive, batch.Frame);
            }
        }
        catch (Exception exception)
        {
            if (batch is not null)
            {
                batch.Renderer.MarkRenderFailure(exception);
            }
        }
        finally
        {
            if (batch is not null)
                batch.Renderer.ReturnRenderBatch(batch);
        }
    }

    private void ReturnRenderBatch(RenderBatch batch)
    {
        if (--queuedCallbacks == 0)
            ReleaseRenderTargetMetadata();
        batch.Primitive = default;
        if (!disposed && batch.Generation == renderGeneration && availableCallbackBatches.Count < MAXIMUM_RETAINED_CALLBACKS)
            availableCallbackBatches.Push(batch);
        else
            batch.Handle.Free();
    }

    private void ReleaseAvailableCallbackBatches()
    {
        while (availableCallbackBatches.TryPop(out var batch))
            batch.Handle.Free();
    }

    private void RenderPrimitive(LiquidGlassPrimitive primitive, int callbackFrame)
    {
        if (!IsReady || context is null || device is null)
        {
            return;
        }
        if (metadataFrame != callbackFrame)
        {
            ReleaseRenderTargetMetadata();
            metadataFrame = callbackFrame;
        }

        ID3D11RenderTargetView* renderTarget = null;
        ID3D11DepthStencilView* depthStencil = null;
        ID3D11Resource* renderTargetResource = null;
        var resourceRetained = false;
        try
        {
            context->OMGetRenderTargets(1, &renderTarget, &depthStencil);
            if (renderTarget is null)
            {
                return;
            }

            D3D11_TEXTURE2D_DESC description;
            if (renderTargetMetadata.TryGetValue((nint)renderTarget, out var metadata))
            {
                renderTargetResource = metadata.Resource;
                description = metadata.Description;
                resourceRetained = true;
            }
            else
            {
                renderTarget->GetResource(&renderTargetResource);
                ((ID3D11Texture2D*)renderTargetResource)->GetDesc(&description);
                if (renderTargetMetadata.Count < 8)
                {
                    renderTarget->AddRef();
                    renderTargetMetadata.Add((nint)renderTarget, new(renderTarget, renderTargetResource, description));
                    resourceRetained = true;
                }
            }
            if (description.SampleDesc.Count != 1)
            {
                throw new InvalidOperationException(
                    "The ImGui render target is multisampled and cannot be sampled by the liquid glass shader.");
            }

            EnsureCaptureTexture(description);
            var viewport = ImGui.GetMainViewport();
            var targetSize = new Vector2(description.Width, description.Height);
            var rectMin = ToFramebuffer(primitive.Min, viewport.Pos, primitive.FramebufferScale, targetSize);
            var rectMax = ToFramebuffer(primitive.Max, viewport.Pos, primitive.FramebufferScale, targetSize);
            var clipMin = ToFramebuffer(primitive.ClipMin, viewport.Pos, primitive.FramebufferScale, targetSize);
            var clipMax = ToFramebuffer(primitive.ClipMax, viewport.Pos, primitive.FramebufferScale, targetSize);
            var mousePosition = ToFramebuffer(
                primitive.MousePosition,
                viewport.Pos,
                primitive.FramebufferScale,
                targetSize);
            var effectPadding = new Vector2(primitive.ProjectionRadius + 1f);
            var scissorMin = Vector2.Max(
                Vector2.Max(clipMin, rectMin - effectPadding),
                Vector2.Zero);
            var scissorMax = Vector2.Min(
                Vector2.Min(clipMax, rectMax + effectPadding),
                targetSize);
            if (scissorMin.X >= scissorMax.X || scissorMin.Y >= scissorMax.Y)
            {
                return;
            }

            var opticalPadding = MathF.Max(
                primitive.Refraction + primitive.LiquidWarp * 1.5f + 2f,
                primitive.ProjectionRadius + 1f);
            var captureMin = Vector2.Max(rectMin - new Vector2(opticalPadding), Vector2.Zero);
            var captureMax = Vector2.Min(rectMax + new Vector2(opticalPadding), targetSize);
            var copyLeft = Math.Clamp((int)MathF.Floor(captureMin.X), 0, (int)description.Width);
            var copyTop = Math.Clamp((int)MathF.Floor(captureMin.Y), 0, (int)description.Height);
            var copyRight = Math.Clamp((int)MathF.Ceiling(captureMax.X), 0, (int)description.Width);
            var copyBottom = Math.Clamp((int)MathF.Ceiling(captureMax.Y), 0, (int)description.Height);
            if (copyLeft >= copyRight || copyTop >= copyBottom)
            {
                return;
            }

            ID3D11ShaderResourceView* nullShaderResource = null;
            context->PSSetShaderResources(0, 1, &nullShaderResource);
            context->OMSetRenderTargets(0, null, null);
            var copyBox = new D3D11_BOX
            {
                left = (uint)copyLeft,
                top = (uint)copyTop,
                right = (uint)copyRight,
                bottom = (uint)copyBottom,
                front = 0,
                back = 1
            };
            context->CopySubresourceRegion(
                (ID3D11Resource*)captureTexture,
                0,
                (uint)copyLeft,
                (uint)copyTop,
                0,
                renderTargetResource,
                0,
                &copyBox);
            context->OMSetRenderTargets(1, &renderTarget, depthStencil);

            var viewportDescription = new D3D11_VIEWPORT(0f, 0f, description.Width, description.Height);
            context->RSSetState(rasterizerState);
            context->RSSetViewports(1, &viewportDescription);
            context->IASetInputLayout(null);
            context->IASetPrimitiveTopology(
                D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            context->VSSetShader(vertexShader, null, 0);
            context->PSSetShader(pixelShader, null, 0);
            context->GSSetShader(null, null, 0);
            context->HSSetShader(null, null, 0);
            context->DSSetShader(null, null, 0);
            context->OMSetDepthStencilState(depthStencilState, 0);
            context->OMSetBlendState(blendState, null, uint.MaxValue);

            var constantBuffer = this.constantBuffer;
            var sampler = this.sampler;
            var backdrop = captureSrv;
            context->PSSetConstantBuffers(0, 1, &constantBuffer);
            context->PSSetSamplers(0, 1, &sampler);
            context->PSSetShaderResources(0, 1, &backdrop);

            D3D11_MAPPED_SUBRESOURCE mapped;
            ThrowIfFailed(context->Map(
                (ID3D11Resource*)this.constantBuffer,
                0,
                D3D11_MAP.D3D11_MAP_WRITE_DISCARD,
                0,
                &mapped));
            var constants = (LiquidGlassConstants*)mapped.pData;
            constants->ScreenRect = new Vector4(description.Width, description.Height, rectMin.X, rectMin.Y);
            constants->RectMouse  = new Vector4(rectMax.X, rectMax.Y, mousePosition.X, mousePosition.Y);
            constants->Shape      = new Vector4(
                primitive.Rounding,
                primitive.Refraction,
                primitive.ProjectionRadius,
                primitive.EdgeWidth);
            constants->Animation  = new Vector4(
                primitive.Time,
                primitive.HoverAmount,
                primitive.GlowStrength,
                primitive.GlowRadius);
            constants->GlowColor  = primitive.GlowColor;
            constants->Material   = new Vector4(
                (float)primitive.Material,
                primitive.LiquidWarp,
                primitive.TintStrength,
                primitive.CornerMask);
            constants->TintColor  = primitive.TintColor;
            constants->Extra      = new Vector4(primitive.Opacity, 0f, 0f, 0f);
            context->Unmap((ID3D11Resource*)this.constantBuffer, 0);

            var scissor = new RECT(
                Math.Clamp((int)MathF.Floor(scissorMin.X), 0, (int)description.Width),
                Math.Clamp((int)MathF.Floor(scissorMin.Y), 0, (int)description.Height),
                Math.Clamp((int)MathF.Ceiling(scissorMax.X), 0, (int)description.Width),
                Math.Clamp((int)MathF.Ceiling(scissorMax.Y), 0, (int)description.Height));
            if (scissor.left < scissor.right && scissor.top < scissor.bottom)
            {
                context->RSSetScissorRects(1, &scissor);
                context->Draw(3, 0);
            }

            context->PSSetShaderResources(0, 1, &nullShaderResource);
        }
        catch (Exception exception)
        {
            MarkRenderFailure(exception);
        }
        finally
        {
            if (!resourceRetained)
                Release(ref renderTargetResource);
            Release(ref depthStencil);
            Release(ref renderTarget);
        }
    }

    private void MarkRenderFailure(Exception exception)
    {
        if (renderFailed)
        {
            return;
        }

        renderFailed = true;
    }

    private void EnsureCaptureTexture(D3D11_TEXTURE2D_DESC sourceDescription)
    {
        if (captureTexture is not null &&
            captureWidth == sourceDescription.Width &&
            captureHeight == sourceDescription.Height &&
            captureFormat == sourceDescription.Format &&
            captureSampleCount == sourceDescription.SampleDesc.Count &&
            captureSampleQuality == sourceDescription.SampleDesc.Quality)
        {
            return;
        }

        Release(ref captureSrv);
        Release(ref captureTexture);

        var captureDescription = sourceDescription;
        captureDescription.MipLevels      = 1;
        captureDescription.ArraySize      = 1;
        captureDescription.Usage          = D3D11_USAGE.D3D11_USAGE_DEFAULT;
        captureDescription.BindFlags      = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
        captureDescription.CPUAccessFlags = 0;
        captureDescription.MiscFlags      = 0;

        ID3D11Texture2D* createdCapture = null;
        ID3D11ShaderResourceView* createdShaderResource = null;
        ThrowIfFailed(device->CreateTexture2D(
            &captureDescription,
            null,
            &createdCapture));
        try
        {
            ThrowIfFailed(device->CreateShaderResourceView(
                (ID3D11Resource*)createdCapture,
                null,
                &createdShaderResource));
        }
        catch
        {
            Release(ref createdCapture);
            throw;
        }

        captureTexture       = createdCapture;
        captureSrv           = createdShaderResource;
        captureWidth         = sourceDescription.Width;
        captureHeight        = sourceDescription.Height;
        captureFormat        = sourceDescription.Format;
        captureSampleCount   = sourceDescription.SampleDesc.Count;
        captureSampleQuality = sourceDescription.SampleDesc.Quality;
    }

    private void ReleaseGraphicsResources()
    {
        ReleaseRenderTargetMetadata();
        Release(ref captureSrv);
        Release(ref captureTexture);
        Release(ref depthStencilState);
        Release(ref rasterizerState);
        Release(ref blendState);
        Release(ref this.sampler);
        Release(ref this.constantBuffer);
        Release(ref pixelShader);
        Release(ref vertexShader);
        Release(ref context);
        Release(ref device);
        captureWidth      = 0;
        captureHeight     = 0;
        initializedDevice = 0;
        initialized       = false;
    }

    private void ReleaseRenderTargetMetadata()
    {
        foreach (var metadata in renderTargetMetadata.Values)
        {
            var resource = metadata.Resource;
            var target = metadata.Target;
            Release(ref resource);
            Release(ref target);
        }
        renderTargetMetadata.Clear();
    }

    private readonly struct RenderTargetMetadata(ID3D11RenderTargetView* target, ID3D11Resource* resource,
        D3D11_TEXTURE2D_DESC description)
    {
        internal readonly ID3D11RenderTargetView* Target = target;
        internal readonly ID3D11Resource* Resource = resource;
        internal readonly D3D11_TEXTURE2D_DESC Description = description;
    }

    private static Vector2 ResolveFramebufferScale()
    {
        var scale = ImGui.GetIO().DisplayFramebufferScale;
        return new Vector2(MathF.Max(scale.X, 0.001f), MathF.Max(scale.Y, 0.001f));
    }

    private static Vector2 ToFramebuffer
    (
        Vector2 position,
        Vector2 viewportPosition,
        Vector2 framebufferScale,
        Vector2 targetSize
    )
    {
        var result = (position - viewportPosition) * framebufferScale;
        return Vector2.Clamp(result, new Vector2(-targetSize.X, -targetSize.Y), targetSize * 2f);
    }

    private static LiquidGlassPrimitive CreatePrimitive
    (
        Vector2             min,
        Vector2             max,
        Vector2             clipMin,
        Vector2             clipMax,
        Vector2             framebufferScale,
        float               radius,
        float               opacity,
        uint                cornerMask,
        LiquidGlassMaterial material,
        float               refraction,
        float               glow,
        UIMotionMode        motionMode,
        float               hoverAmount,
        float               time
    )
    {
        var preset = LiquidGlassMaterialPreset.For(material);
        var pixelScale = MathF.Max(framebufferScale.X, framebufferScale.Y);
        var animationScale = motionMode switch
        {
            UIMotionMode.Full => 1f,
            UIMotionMode.Reduced => 0.5f,
            _ => 0f
        };
        return new LiquidGlassPrimitive(
            min,
            max,
            clipMin,
            clipMax,
            ImGui.GetIO().MousePos,
            MathF.Max(0f, radius) * pixelScale,
            Math.Clamp(opacity, 0f, 1f),
            cornerMask,
            preset,
            MathF.Max(0f, refraction) * preset.RefractionScale * pixelScale,
            MathF.Max(0f, glow) * preset.GlowScale * animationScale,
            Math.Clamp(hoverAmount, 0f, 1f) * animationScale,
            motionMode == UIMotionMode.Full ? time : 0f,
            preset.LiquidWarp * pixelScale * animationScale,
            framebufferScale);
    }

    private static uint GetCornerMask(ImDrawFlags corners)
    {
        if (corners == ImDrawFlags.None)
        {
            return 0x0Fu;
        }

        var mask = 0u;
        if ((corners & ImDrawFlags.RoundCornersTopLeft) != 0)
        {
            mask |= 0x01u;
        }

        if ((corners & ImDrawFlags.RoundCornersTopRight) != 0)
        {
            mask |= 0x02u;
        }

        if ((corners & ImDrawFlags.RoundCornersBottomRight) != 0)
        {
            mask |= 0x04u;
        }

        if ((corners & ImDrawFlags.RoundCornersBottomLeft) != 0)
        {
            mask |= 0x08u;
        }

        return mask;
    }

    private static CompiledShader CompileShader
    (
        string source,
        string entryPoint,
        string profile
    )
    {
        var sourceBytes = Encoding.UTF8.GetBytes(source);
        var entryBytes = Encoding.ASCII.GetBytes(entryPoint + "\0");
        var profileBytes = Encoding.ASCII.GetBytes(profile + "\0");
        fixed (byte* sourcePointer = sourceBytes)
        fixed (byte* entryPointer = entryBytes)
        fixed (byte* profilePointer = profileBytes)
        {
            ID3DBlob* code = null;
            ID3DBlob* errors = null;
            var hr = (int)DirectX.D3DCompile(
                sourcePointer,
                (nuint)sourceBytes.Length,
                null,
                null,
                null,
                (sbyte*)entryPointer,
                (sbyte*)profilePointer,
                0,
                0,
                &code,
                &errors);
            if (hr < 0 || code is null)
            {
                var message = errors is null
                    ? $"D3DCompile failed with HRESULT 0x{hr:X8}."
                    : Marshal.PtrToStringAnsi(
                          (nint)errors->GetBufferPointer(),
                          (int)errors->GetBufferSize())
                      ?? $"D3DCompile failed with HRESULT 0x{hr:X8}.";
                Release(ref errors);
                Release(ref code);
                throw new InvalidOperationException(message.Trim());
            }

            Release(ref errors);
            return new CompiledShader(code);
        }
    }

    private static void ThrowIfFailed(int hr)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
    }

    private static void Release<T>(ref T* pointer) where T : unmanaged
    {
        if (pointer is null)
        {
            return;
        }

        ((IUnknown*)pointer)->Release();
        pointer = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LiquidGlassConstants
    {
        public Vector4 ScreenRect;
        public Vector4 RectMouse;
        public Vector4 Shape;
        public Vector4 Animation;
        public Vector4 GlowColor;
        public Vector4 Material;
        public Vector4 TintColor;
        public Vector4 Extra;
    }

    private readonly record struct LiquidGlassPrimitive
    (
        Vector2                   Min,
        Vector2                   Max,
        Vector2                   ClipMin,
        Vector2                   ClipMax,
        Vector2                   MousePosition,
        float                     Rounding,
        float                     Opacity,
        uint                      CornerMask,
        LiquidGlassMaterialPreset Preset,
        float                     Refraction,
        float                     GlowStrength,
        float                     HoverAmount,
        float                     Time,
        float                     LiquidWarp,
        Vector2                   FramebufferScale
    )
    {
        public Vector4 GlowColor => Preset.GlowColor;

        public Vector4 TintColor => Preset.TintColor;

        public float EdgeWidth => Preset.EdgeWidth * MathF.Max(FramebufferScale.X, FramebufferScale.Y);

        public float GlowRadius => Preset.GlowRadius * MathF.Max(FramebufferScale.X, FramebufferScale.Y);

        public float TintStrength => Preset.TintStrength;

        public LiquidGlassMaterial Material => Preset.Material;

        public float ProjectionRadius => Material == LiquidGlassMaterial.Accent
            ? MathF.Min(Refraction * 2f, (Max.Y - Min.Y) * MathF.Max(FramebufferScale.X, FramebufferScale.Y) * 0.45f)
            : 0f;
    }

    private readonly record struct LiquidGlassMaterialPreset
    (
        LiquidGlassMaterial Material,
        float               RefractionScale,
        float               EdgeWidth,
        float               LiquidWarp,
        float               GlowScale,
        float               GlowRadius,
        float               TintStrength,
        Vector4             TintColor,
        Vector4             GlowColor
    )
    {
        public static LiquidGlassMaterialPreset For(LiquidGlassMaterial material) => material switch
        {
            LiquidGlassMaterial.Control => new(material, 0.92f, 22f, 1.00f, 0.75f, 96f, 0.035f,
                OmniTheme.Tokens.Surface with
                {
                    W = 1f
                }, Vector4.One),
            LiquidGlassMaterial.Accent => new(material, 1.26f, 24f, 1.22f, 1.20f, 115f, 0.035f,
                OmniTheme.Tokens.Accent with
                {
                    W = 1f
                }, Vector4.Lerp(OmniTheme.Tokens.Accent, Vector4.One, 0.45f)),
            _ => new(material, 1.00f, 34f, 1.40f, 1.00f, 125f, 0f,
                Vector4.Zero, Vector4.One)
        };
    }

    internal enum LiquidGlassMaterial
    {
        Clear = 0,
        Control = 2,
        Accent = 3
    }

    private sealed class RenderBatch
    {
        public RenderBatch(LiquidGlassRenderer renderer)
        {
            Renderer = renderer;
            Handle = GCHandle.Alloc(this);
        }

        public LiquidGlassRenderer Renderer { get; }
        public GCHandle             Handle;
        public LiquidGlassPrimitive Primitive;
        public int                  Generation;
        public int                  Frame;
    }

    private sealed class CompiledShader(ID3DBlob* blob) : IDisposable
    {
        private ID3DBlob* blob = blob;

        public void* Pointer => this.blob->GetBufferPointer();

        public nuint Size => this.blob->GetBufferSize();

        public void Dispose() => Release(ref this.blob);
    }

    #region 常量

    private const int MAXIMUM_RETAINED_CALLBACKS = 512;

    private const int IDLE_CAPTURE_RELEASE_FRAMES = 60;

    #endregion
}
