using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace TreeTools.Tooltips.Adapters;

// 悬浮窗从隐藏恢复显示时，同一 AtkModule::Update 帧内会先后经脏数组刷新与打开状态切换两次触发 OnRequestedUpdate，
// 客户端仅在下一帧 Agent Update 归零 NumberArray 更新掩码。按 AgentModule.FrameCounter 去重避免把首轮改写当原文二次处理。
internal unsafe struct TooltipFrameMaskGuard
{
    private bool hasFrame;
    private uint frameCounter;
    private int  handledMask;

    public bool TryAcquire
    (
        int      rawMask,
        int      relevantMask,
        int      fullUpdateBit,
        out uint currentFrame,
        out bool hasCurrentFrame
    )
    {
        var masked = rawMask & relevantMask;
        if (masked == 0)
        {
            currentFrame    = 0;
            hasCurrentFrame = false;
            return false;
        }

        var agentModule = AgentModule.Instance();
        if (agentModule == null)
        {
            currentFrame    = 0;
            hasCurrentFrame = false;
            return true;
        }

        currentFrame    = agentModule->FrameCounter;
        hasCurrentFrame = true;
        if (!hasFrame || frameCounter != currentFrame)
        {
            hasFrame     = true;
            frameCounter = currentFrame;
            handledMask  = 0;
        }

        if ((masked & fullUpdateBit) != 0)
        {
            if ((handledMask & fullUpdateBit) != 0)
                return false;

            handledMask |= relevantMask;
            return true;
        }

        if ((handledMask & masked) == masked)
            return false;

        handledMask |= masked;
        return true;
    }

    public void Reset() => this = default;
}
