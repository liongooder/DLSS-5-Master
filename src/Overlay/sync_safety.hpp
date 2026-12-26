// Copyright(c)2026 Liongooder. Completion proofs for the separate overlay helper.
#pragma once
#include <cstdint>
#include <limits>
namespace overlay::sync {
enum class Wake { signaled, timeout, failed };
enum class Completion { complete, missing, invalid_value, device_removed, event_reset_failed, event_arm_failed, timeout, wait_failed, unproven_wake };
inline const char* Name(Completion result) noexcept {
 switch(result){case Completion::complete:return "complete";case Completion::missing:return "missing";
 case Completion::invalid_value:return "invalid_value";case Completion::device_removed:return "device_removed";
 case Completion::event_reset_failed:return "event_reset_failed";case Completion::event_arm_failed:return "event_arm_failed";
 case Completion::timeout:return "timeout";case Completion::wait_failed:return "wait_failed";default:return "unproven_wake";}
}
// Ops: Completed(), Reset(), Arm(value), Wait(milliseconds), Now(). A wake is
// only a notification. The actual non-sentinel fence value is the sole proof.
template<class Ops> Completion Wait(Ops&ops,uint64_t value,uint32_t timeout) {
 constexpr auto removed=std::numeric_limits<uint64_t>::max();
 if(value==removed)return Completion::invalid_value;
 auto completed=ops.Completed();if(completed==removed)return Completion::device_removed;
 if(completed>=value)return Completion::complete;
 const auto start=ops.Now();if(!ops.Reset())return Completion::event_reset_failed;
 if(!ops.Arm(value))return Completion::event_arm_failed;
 for(unsigned wakes=0;wakes<64;++wakes){
  completed=ops.Completed();if(completed==removed)return Completion::device_removed;
  if(completed>=value)return Completion::complete;
  const auto elapsed=ops.Now()-start;if(elapsed>=timeout)return Completion::timeout;
  const auto wake=ops.Wait(static_cast<uint32_t>(timeout-elapsed));
  if(wake==Wake::failed)return Completion::wait_failed;
  completed=ops.Completed();if(completed==removed)return Completion::device_removed;
  if(completed>=value)return Completion::complete;
  if(wake==Wake::timeout)return Completion::timeout;
 }
 return Completion::unproven_wake;
}
enum class FrameFenceState { ready, pending, slow, recovered, timed_out, device_removed, invalid_value };

// The present loop polls one outstanding frame without re-arming an event or
// submitting more work. A slow frame can finish later and still be proven safe.
class FrameFenceWait {
public:
    static constexpr uint64_t slow_ms = 2000;
    static constexpr uint64_t timeout_ms = 8000;

    FrameFenceState Poll(uint64_t completed, uint64_t required, uint64_t now) noexcept
    {
        constexpr auto removed = std::numeric_limits<uint64_t>::max();
        if (required == removed) return FrameFenceState::invalid_value;
        if (completed == removed) return FrameFenceState::device_removed;
        if (completed >= required)
        {
            const bool recovered = waiting_for_ == required && reported_slow_;
            waiting_for_ = 0;
            reported_slow_ = false;
            return recovered ? FrameFenceState::recovered : FrameFenceState::ready;
        }
        if (waiting_for_ != required)
        {
            waiting_for_ = required;
            started_at_ = now;
            reported_slow_ = false;
        }

        const auto elapsed = now - started_at_;
        if (elapsed >= timeout_ms) return FrameFenceState::timed_out;
        if (elapsed >= slow_ms && !reported_slow_)
        {
            reported_slow_ = true;
            return FrameFenceState::slow;
        }
        return FrameFenceState::pending;
    }

private:
    uint64_t waiting_for_ = 0;
    uint64_t started_at_ = 0;
    bool reported_slow_ = false;
};

enum class Submission { accepted, close_failed, signal_failed };
// Execute is void in D3D12. A returned Execute followed by failed Signal is
// uncertain submitted ownership, never permission to recycle or free a list.
template<class Ops> Submission Submit(Ops&ops,uint64_t value) {
 if(!ops.Close())return Submission::close_failed;
 ops.Execute();if(!ops.Signal(value))return Submission::signal_failed;
 return Submission::accepted;
}
}
