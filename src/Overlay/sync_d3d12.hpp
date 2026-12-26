// Copyright(c)2026 Liongooder. No queue submission, signal fabrication or ownership release.
#pragma once
#include <windows.h>
#include <d3d12.h>
#include "sync_safety.hpp"
namespace overlay::sync {
enum class FaultSource { policy, win32, hresult };
struct CompletionProof { Completion status;FaultSource source=FaultSource::policy;uint32_t raw=0; };
struct D3D12FenceOps {
 ID3D12Fence* fence;HANDLE event;
 FaultSource source=FaultSource::policy;uint32_t raw=0;
 uint64_t Completed()const noexcept{return fence->GetCompletedValue();}
 bool Reset()noexcept{if(ResetEvent(event))return true;source=FaultSource::win32;raw=GetLastError();return false;}
 bool Arm(uint64_t value)noexcept{const auto result=fence->SetEventOnCompletion(value,event);if(SUCCEEDED(result))return true;source=FaultSource::hresult;raw=static_cast<uint32_t>(result);return false;}
 Wake Wait(uint32_t milliseconds)noexcept{
  const auto result=WaitForSingleObject(event,milliseconds);
  if(result==WAIT_FAILED){source=FaultSource::win32;raw=GetLastError();}
  return result==WAIT_OBJECT_0?Wake::signaled:result==WAIT_TIMEOUT?Wake::timeout:Wake::failed;
 }
 uint64_t Now()const noexcept{return GetTickCount64();}
};
inline CompletionProof WaitFenceDetailed(ID3D12Fence*fence,HANDLE event,uint64_t value,uint32_t timeout) {
 if(!fence||!event)return {Completion::missing};
 D3D12FenceOps ops{fence,event};const auto status=Wait(ops,value,timeout);return {status,ops.source,ops.raw};
}
inline Completion WaitFence(ID3D12Fence*fence,HANDLE event,uint64_t value,uint32_t timeout) {
 return WaitFenceDetailed(fence,event,value,timeout).status;
}
}
