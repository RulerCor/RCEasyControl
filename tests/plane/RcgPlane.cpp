#include "PlaneFixture.h"

#include <algorithm>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <limits>
#include <vector>

namespace plane {
namespace {

enum class Lane { PlaneFull, WatchFull, PlaneBox, WatchBox };
constexpr std::array Lanes{Lane::PlaneFull, Lane::WatchFull, Lane::PlaneBox, Lane::WatchBox};
constexpr std::array LaneNames{"plane_full", "watch_full", "plane_box", "watch_box"};
const char* Name(Lane lane) { return LaneNames[static_cast<size_t>(lane)]; }
bool Boxed(Lane lane) { return lane == Lane::PlaneBox || lane == Lane::WatchBox; }
bool Strided(Lane lane) { return lane == Lane::PlaneFull || lane == Lane::PlaneBox; }

enum class Action { Collect, StopHealth, RejectHealth, RejectPlane, PreCancel, LiveCancel, Hold, StaleBox };
constexpr HRESULT PlaneRejection = MAKE_HRESULT(SEVERITY_ERROR, FACILITY_ITF, 0x251);
constexpr UINT ProbeInterval = 50, ProbeDuration = 4500;

struct Plan {
    const char* test;
    Lane lane;
    size_t scene;
    int round{};
    Action action{Action::Collect};
    size_t count{1};
    UINT interval{ProbeInterval};
    UINT duration{ProbeDuration};
};

struct Sample {
    Microseconds offset{}, gap{-1}, cpu{}, cpuDelta{}, rowCopy{-1}, validate{-1};
    UINT setup{}, frame{}, copy{}, pitch{}, route{};
    int actualWidth{-1}, actualHeight{-1}, actualSourceWidth{-1}, actualSourceHeight{-1};
    int sequence{-1}, badRow{-1}, badByte{-1};
    bool routeOk{}, patternOk{};
    const char* detail{"ok"};
};

using Cards = std::array<std::vector<BYTE>, 2>;

class Csv {
public:
    Csv(const std::filesystem::path& path, const char* header)
        : file_(_wfopen(path.c_str(), L"wbx"), std::fclose) {
        Require(!!file_, "csv_create");
        std::fputs(header, Get());
        Flush();
    }
    FILE* Get() const { return file_.get(); }
    void Flush() const { Require(std::fflush(Get()) == 0 && !std::ferror(Get()), "csv_write"); }

private:
    std::unique_ptr<FILE, decltype(&std::fclose)> file_;
};

constexpr char SampleHeader[] = "scene,round,lane,delivery,source_width,source_height,left,top,width,height,"
    "actual_source_width,actual_source_height,actual_width,actual_height,"
    "offset_us,gap_us,first_frame_us,abi_setup_us,abi_frame_us,abi_copy_us,row_copy_us,validate_us,"
    "process_cpu_from_call_us,process_cpu_delta_us,active_bytes,pitch_bytes,padding_bytes_per_row,"
    "route,route_ok,pattern_sequence,sequence_ok,pattern_ok,bad_row,bad_row_byte,detail\n";

class WatchRun;

struct Log {
    Csv checks, first, samples;

    explicit Log(const std::filesystem::path& dir)
        : checks(dir / L"checks.csv", "test,scene,round,lane,status,hr,health,planes,call_us,observed_us,detail\n"),
          first(dir / L"first-frames.csv", SampleHeader), samples(dir / L"samples.csv", SampleHeader) {}

    void Check(const char* test, const char* scene, int round, const char* lane, const char* status,
               HRESULT hr, int health, int planes, Microseconds call, Microseconds observed,
               const char* detail) const {
        std::fprintf(checks.Get(), "%s,%s,%d,%s,%s,0x%08lX,%d,%d,%lld,%lld,%s\n", test, scene, round, lane,
            status, static_cast<unsigned long>(hr), health, planes, call, observed, detail);
        checks.Flush();
    }
    void Result(const char* status, HRESULT hr, const char* detail) const {
        Check("suite", "", 0, "", status, hr, -1, -1, -1, -1, detail);
    }
    void Trace(const WatchRun& run) const;
};

int Sequence(const std::vector<BYTE>& tight, Region area, const Scene& scene) {
    const auto greenAt = [&](int x, int y) { return tight[(size_t(y) * area.width + x) * 4 + 1]; };
    for (int seq : {scene.firstSequence, scene.firstSequence + 1}) {
        const int expected = Green(seq);
        const auto matches = [&](int x, int y) { return std::abs(int(greenAt(x, y)) - expected) <= 4; };
        if (matches(0, 0) && matches(area.width - 1, 0) && matches(0, area.height - 1) &&
            matches(area.width - 1, area.height - 1) && matches(area.width / 2, area.height / 2)) return seq;
    }
    return -1;
}

bool ValidRoute(UINT route, const Scene& scene, bool box) {
    if (box) return route == RcgPreviewTile;
    if (scene.Scaled()) return route == RcgScaled || route == RcgDirect;
    return route == RcgFull || route == RcgDirect;
}

class WatchRun {
public:
    const Plan plan;
    const Scene& scene;
    const Region area;
    const size_t rowBytes;
    Event firstPlane;
    Event localCancel;
    std::atomic<bool> returned{false}, unexpectedCallback{false};
    int health{}, planes{};
    Clock::time_point begin{}, end{}, firstArrival{}, cancelledAt{}, holdBegin{}, holdEnd{};
    HRESULT hr{E_UNEXPECTED};
    UINT duration{};
    const char* issue{};
    std::vector<Sample> metrics;
    std::vector<BYTE> tight;

    WatchRun(Plan p, const Fixture& fixture, const Cards* reference)
        : plan(p), scene(Scenes[p.scene]), area(scene.Area(Boxed(p.lane))), rowBytes(size_t(area.width) * 4),
          fixture_(fixture), reference_(reference), box_(scene.Box()),
          currentScene_(p.action == Action::StaleBox ? Scenes[1] : scene) {
        metrics.reserve(plan.count);
        tight.resize(rowBytes * area.height);
    }

    void Invoke(const Api& api, const Budget& budget) {
        duration = budget.Clip(plan.duration);
        cancel_ = budget.cancel.Get();
        if (plan.action == Action::PreCancel || plan.action == Action::LiveCancel) cancel_ = localCancel.Get();
        if (plan.action == Action::PreCancel) Require(localCancel.Set(), "pre_cancel_signal");
        Require(fixture_.Valid(currentScene_), "fixture_before_watch", 2);
        RcgRequest request{};
        request.frame = {sizeof(request), RcFrameBurst, fixture_.Window(), GetCurrentProcessId(), MaxSide, cancel_};
        caller_ = GetCurrentThreadId();
        startCpu_ = previousCpu_ = ProcessCpuUs();
        before_ = fixture_.Submissions(plan.scene);
        begin = Clock::now();
        if (Strided(plan.lane)) {
            hr = api.plane(&request, Boxed(plan.lane) ? &box_ : nullptr, plan.interval, duration, Plane, this);
        } else if (Boxed(plan.lane)) {
            hr = api.watchBox(&request, &box_, plan.interval, duration, Legacy, this);
        } else {
            hr = api.watch(&request, plan.interval, duration, Legacy, this);
        }
        returned = true;
        end = Clock::now();
        if (!issue && !fixture_.Valid(currentScene_)) issue = "fixture_after_watch";
    }

    void ReleasePixels() { std::vector<BYTE>().swap(tight); }

    const char* CallbackIssue() const {
        return unexpectedCallback ? "unexpected_or_late_callback" : issue;
    }

private:
    static HRESULT WINAPI Plane(const RcFrameResult* borrowed, UINT pitch, void* context) noexcept {
        return static_cast<WatchRun*>(context)->OnCallback(borrowed, pitch);
    }
    static HRESULT WINAPI Legacy(const RcFrameResult* borrowed, void* context) noexcept {
        return static_cast<WatchRun*>(context)->OnCallback(borrowed, 0);
    }

    HRESULT Finish(HRESULT status) {
        terminal_ = true;
        return status;
    }
    HRESULT Fail(const char* detail) {
        issue = detail;
        return Finish(E_UNEXPECTED);
    }

    HRESULT OnCallback(const RcFrameResult* borrowed, UINT pitch) noexcept {
        const auto arrival = Clock::now();
        const auto submitted = fixture_.Submissions(plan.scene);
        if (returned || caller_ != GetCurrentThreadId() || terminal_) {
            unexpectedCallback = true;
            return E_UNEXPECTED;
        }
        const auto cpu = borrowed ? ProcessCpuUs() : -1;
        if (!fixture_.Valid(currentScene_)) return Fail("fixture_callback_authorization");
        if (!borrowed) {
            ++health;
            if (pitch != 0) return Fail("health_nonzero_pitch");
            if (plan.action == Action::StopHealth) return Finish(S_FALSE);
            if (plan.action == Action::RejectHealth) return Finish(E_ACCESSDENIED);
            if (WaitForSingleObject(cancel_, 0) == WAIT_OBJECT_0) return Finish(E_ABORT);
            return S_OK;
        }

        ++planes;
        if (planes == 1) firstArrival = arrival;
        if (plan.action == Action::PreCancel || WaitForSingleObject(cancel_, 0) == WAIT_OBJECT_0) {
            return Fail("plane_after_cancellation");
        }
        if (plan.action == Action::StaleBox) return Fail("stale_box_delivered_plane");
        if (!health) return Fail("plane_without_health_check");
        if (metrics.size() >= plan.count) return Fail("extra_plane");

        auto& sample = metrics.emplace_back();
        sample.offset = Us(arrival - begin);
        if (metrics.size() > 1) sample.gap = Us(arrival - previousArrival_);
        sample.cpu = cpu >= 0 && startCpu_ >= 0 ? cpu - startCpu_ : -1;
        sample.cpuDelta = cpu >= 0 && previousCpu_ >= 0 ? cpu - previousCpu_ : -1;
        previousArrival_ = arrival;
        previousCpu_ = cpu;
        if (borrowed->bytes != sizeof(RcFrameResult)) return Fail(sample.detail = "plane_metadata_size");
        sample.actualWidth = borrowed->width;
        sample.actualHeight = borrowed->height;
        sample.actualSourceWidth = borrowed->sourceWidth;
        sample.actualSourceHeight = borrowed->sourceHeight;
        sample.setup = borrowed->setupUs;
        sample.frame = borrowed->frameUs;
        sample.copy = borrowed->copyUs;
        sample.route = borrowed->route;
        sample.routeOk = ValidRoute(borrowed->route, scene, Boxed(plan.lane));
        if (!Strided(plan.lane)) pitch = static_cast<UINT>(rowBytes);
        sample.pitch = pitch;
        if (!borrowed->pixels || sample.actualWidth != area.width || sample.actualHeight != area.height ||
            sample.actualSourceWidth != scene.source.width || sample.actualSourceHeight != scene.source.height) {
            return Fail(sample.detail = "plane_metadata");
        }
        if (!sample.routeOk) return Fail(sample.detail = "plane_route");
        const auto span = size_t(area.height - 1) * pitch + rowBytes;
        const auto address = reinterpret_cast<std::uintptr_t>(borrowed->pixels);
        if (pitch < rowBytes || span > (std::numeric_limits<std::uintptr_t>::max)() - address) {
            return Fail(sample.detail = "plane_pitch");
        }

        const auto copyBegin = Clock::now();
        for (int y = 0; y < area.height; ++y) {
            std::memcpy(tight.data() + y * rowBytes, borrowed->pixels + size_t(y) * pitch, rowBytes);
        }
        const auto copied = Clock::now();
        sample.rowCopy = Us(copied - copyBegin);
        sample.sequence = Sequence(tight, area, scene);
        if (sample.sequence < 0) {
            // Report just the test pattern markers. Never skip a failed first frame.
            std::fprintf(stderr, "Invalid card %s %s #%d, expected G=%d/%d, markers G/A:",
                scene.name, Name(plan.lane), planes, Green(scene.firstSequence), Green(scene.firstSequence + 1));
            const size_t count = size_t(area.width) * area.height;
            const size_t center = size_t(area.height / 2) * area.width + area.width / 2;
            for (const size_t index : std::array<size_t, 5>{0, size_t(area.width - 1), count - area.width,
                    count - 1, center}) {
                std::fprintf(stderr, " %d/%d", tight[index * 4 + 1], tight[index * 4 + 3]);
            }
            std::fprintf(stderr, " begin_us=%lld arrival_us=%lld previous_ab_us=%lld/%lld current_ab_us=%lld/%lld\n",
                Us(begin.time_since_epoch()), Us(arrival.time_since_epoch()), before_[0], before_[1],
                submitted[0], submitted[1]);
            return Fail(sample.detail = "pattern_sequence");
        }
        if (reference_ && !Compare(sample)) return Fail(sample.detail = "bgra_mismatch");
        sample.patternOk = reference_ != nullptr;
        sample.validate = Us(Clock::now() - copied);

        if (plan.action == Action::Hold) {
            holdBegin = Clock::now();
            if (!firstPlane.Set()) return Fail("hold_first_signal");
            std::this_thread::sleep_for(750ms);
            holdEnd = Clock::now();
            return Finish(S_FALSE);
        }
        if (plan.action == Action::LiveCancel) {
            if (!firstPlane.Set() || !localCancel.Wait(1500)) return Fail("live_cancel_signal_missing");
            return Finish(S_OK);
        }
        if (plan.action == Action::RejectPlane) return Finish(PlaneRejection);
        return metrics.size() == plan.count ? Finish(S_FALSE) : S_OK;
    }

    bool Compare(Sample& sample) const {
        const auto& full = (*reference_)[sample.sequence - scene.firstSequence];
        const auto stride = size_t(scene.preview.width) * 4;
        for (int y = 0; y < area.height; ++y) {
            const auto* expected = full.data() + size_t(y + area.top) * stride + 4 * area.left;
            const auto* actual = tight.data() + y * rowBytes;
            if (std::memcmp(actual, expected, rowBytes) != 0) {
                sample.badRow = y;
                sample.badByte = static_cast<int>(std::mismatch(actual, actual + rowBytes, expected).first - actual);
                return false;
            }
        }
        return true;
    }

    const Fixture& fixture_;
    Fixture::Stamps before_{};
    const Cards* reference_;
    const RcgPreviewBox box_;
    const Scene& currentScene_;
    std::atomic<DWORD> caller_{};
    bool terminal_{};
    HANDLE cancel_{};
    Microseconds startCpu_{-1}, previousCpu_{-1};
    Clock::time_point previousArrival_{};
};

void Log::Trace(const WatchRun& run) const {
    const auto& a = run.area;
    for (size_t i = 0; i < run.metrics.size(); ++i) {
        const auto& m = run.metrics[i];
        const auto padding = m.pitch < run.rowBytes ? -1 : static_cast<long long>(m.pitch - run.rowBytes);
        const auto active = m.rowCopy < 0 ? size_t{0} : run.rowBytes * a.height;
        std::fprintf(i ? samples.Get() : first.Get(),
            "%s,%d,%s,%zu,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d,%lld,%lld,%lld,%u,%u,%u,%lld,%lld,%lld,%lld,%zu,%u,%lld,"
            "%u,%d,%d,%d,%d,%d,%d,%s\n",
            run.scene.name, run.plan.round, Name(run.plan.lane), i + 1, run.scene.source.width,
            run.scene.source.height, a.left, a.top, a.width, a.height, m.actualSourceWidth, m.actualSourceHeight,
            m.actualWidth, m.actualHeight, m.offset, m.gap, run.metrics[0].offset,
            m.setup, m.frame, m.copy, m.rowCopy, m.validate, m.cpu, m.cpuDelta, active, m.pitch, padding,
            m.route, m.routeOk, m.sequence, m.sequence >= 0, m.patternOk, m.badRow, m.badByte, m.detail);
    }
    first.Flush();
    samples.Flush();
}

bool SameRgb(Pixel a, Pixel b, int tolerance) {
    return std::abs(int(a.blue) - b.blue) <= tolerance && std::abs(int(a.green) - b.green) <= tolerance &&
        std::abs(int(a.red) - b.red) <= tolerance;
}

struct PatternCheck { int checked{}, bad{}, firstX{-1}, firstY{-1}; };

PatternCheck VerifyReference(const WatchRun& run, int sequence) {
    const auto& scene = run.scene;
    const auto [width, height] = scene.preview;
    PatternCheck result;
    const auto compare = [&](int x, int y, Pixel expected, int tolerance) {
        const auto* p = run.tight.data() + (size_t(y) * width + x) * 4;
        ++result.checked;
        if (SameRgb({p[0], p[1], p[2], p[3]}, expected, tolerance)) return;
        if (!result.bad++) { result.firstX = x; result.firstY = y; }
    };
    if (!scene.Scaled()) {
        for (int y = 0; y < height; ++y) {
            for (int x = 0; x < width; ++x) compare(x, y, Pattern(scene, x, y, sequence), 0);
        }
        return result;
    }

    // Sample stable interiors in the source grid, including clamped edge pixels.
    constexpr int radius = 7;
    for (int y = 0; ; y = (std::min)(height - 1, y + 23)) {
        for (int x = 0; ; x = (std::min)(width - 1, x + 29)) {
            const int sx = (2 * x + 1) * scene.source.width / (2 * width);
            const int sy = (2 * y + 1) * scene.source.height / (2 * height);
            const auto expected = Pattern(scene, sx, sy, sequence);
            bool stable = true;
            for (int dy : {-radius, radius}) {
                for (int dx : {-radius, radius}) {
                    stable &= SameRgb(expected, Pattern(scene, std::clamp(sx + dx, 0, scene.source.width - 1),
                        std::clamp(sy + dy, 0, scene.source.height - 1), sequence), 0);
                }
            }
            if (stable) compare(x, y, expected, 4);
            if (x == width - 1) break;
        }
        if (y == height - 1) break;
    }
    return result;
}

class Suite {
public:
    Suite(const Api& api, const Budget& budget, const Fixture& fixture, const Log& log,
          std::vector<std::unique_ptr<WatchRun>>& runs)
        : api_(api), budget_(budget), fixture_(fixture), log_(log), runs_(runs) {}

    void Run(size_t sampleCount, UINT interval) {
        Reference(0);
        Contracts();
        Reference(1);
        for (int round = 1; round <= 2; ++round) {
            for (size_t i = 0; i < Scenes.size(); ++i) {
                const size_t scene = round == 1 ? i : Scenes.size() - i - 1;
                fixture_.Set(scene, Fixture::Alternate);
                for (size_t j = 0; j < Lanes.size(); ++j) {
                    const auto lane = Lanes[round == 1 ? j : Lanes.size() - j - 1];
                    Measure(scene, lane, round, sampleCount, interval);
                }
            }
        }
        for (size_t scene = 0; scene < Scenes.size(); ++scene) {
            log_.Check("padding_coverage", Scenes[scene].name, 0, "plane_box", boxPadding_[scene] ? "pass" :
                "incomplete", S_OK, -1, -1, -1, -1, boxPadding_[scene] ? "positive_padding" : "all_pitches_tight");
        }
        log_.Check("padding_coverage", Scenes[1].name, 0, "plane_full", oddPadding_ ? "pass" : "incomplete",
            S_OK, -1, -1, -1, -1, oddPadding_ ? "positive_padding" : "all_pitches_tight");
        Require(boxPadding_[0] && boxPadding_[1] && oddPadding_, "padding_not_observed", 2);
    }

private:
    WatchRun& Add(Plan plan, const Cards* cards) {
        runs_.push_back(std::make_unique<WatchRun>(plan, fixture_, cards));
        return *runs_.back();
    }

    void Reset(size_t scene) const {
        budget_.Clip(1);
        Require(fixture_.Valid(Scenes[scene]), "fixture_before_close", 2);
        api_.close(fixture_.Window());
    }

    void Check(const WatchRun& run, bool ok, const char* detail, int exitCode = 1,
               Microseconds observed = -1, const char* passDetail = "ok") const {
        if (const auto* callbackIssue = run.CallbackIssue()) {
            ok = false;
            detail = callbackIssue;
            exitCode = 1;
        }
        log_.Check(run.plan.test, run.scene.name, run.plan.round, Name(run.plan.lane), ok ? "pass" :
            (exitCode == 2 ? "incomplete" : "fail"), run.hr, run.health, run.planes,
            Us(run.end - run.begin), observed, ok ? passDetail : detail);
        Require(ok, detail, exitCode, run.hr);
    }

    void Reference(size_t scene) {
        for (int phase = 0; phase < 2; ++phase) {
            fixture_.Set(scene, phase);
            Reset(scene);
            std::this_thread::sleep_for(160ms);
            auto& run = Add({phase ? "reference_b" : "reference_a", Lane::WatchFull, scene}, nullptr);
            run.Invoke(api_, budget_);
            Check(run, SUCCEEDED(run.hr) && run.metrics.size() == 1, "reference_frame_missing", 2);
            const auto expected = run.scene.firstSequence + phase;
            Check(run, run.metrics[0].sequence == expected, "reference_sequence_wrong");
            const auto result = VerifyReference(run, expected);
            log_.Check("reference_pattern", run.scene.name, 0, Name(run.plan.lane), result.bad ? "fail" : "pass",
                run.hr, run.health, run.planes, Us(run.end - run.begin), -1,
                result.bad ? "synthetic_rgb_mismatch" : "synthetic_rgb_match");
            std::printf("reference %s sequence=%d checked=%d mismatch=%d first=(%d,%d)\n",
                run.scene.name, expected, result.checked, result.bad, result.firstX, result.firstY);
            Require(result.checked > 0 && result.bad == 0, "reference_pattern_mismatch");
            cards_[scene][phase] = std::move(run.tight);
        }
    }

    void Contracts() {
        constexpr size_t scene = 0;
        for (bool box : {false, true}) {
            const auto lane = box ? Lane::PlaneBox : Lane::PlaneFull;
            for (Action action : {Action::StopHealth, Action::RejectHealth, Action::Collect,
                                  Action::RejectPlane, Action::PreCancel, Action::LiveCancel}) {
                const char* name = "stop_plane";
                switch (action) {
                    case Action::StopHealth: name = "stop_health"; break;
                    case Action::RejectHealth: name = "reject_health"; break;
                    case Action::RejectPlane: name = "reject_plane"; break;
                    case Action::PreCancel: name = "pre_cancel"; break;
                    case Action::LiveCancel: name = "live_cancel"; break;
                    default: break;
                }
                Reset(scene);
                auto& run = Add({name, lane, scene, 0, action}, &cards_[scene]);
                if (action == Action::LiveCancel) {
                    std::jthread signal([&] {
                        if (run.firstPlane.Wait(ProbeDuration) && !run.returned) {
                            run.cancelledAt = Clock::now();
                            run.localCancel.Set();
                        }
                    });
                    run.Invoke(api_, budget_);
                    run.firstPlane.Set();
                } else {
                    run.Invoke(api_, budget_);
                }

                bool ok{};
                Microseconds observed = -1;
                switch (action) {
                    case Action::StopHealth: ok = run.health == 1 && !run.planes && SUCCEEDED(run.hr); break;
                    case Action::RejectHealth: ok = run.health == 1 && !run.planes && run.hr == E_ACCESSDENIED; break;
                    case Action::RejectPlane: ok = run.planes == 1 && run.hr == PlaneRejection; break;
                    case Action::PreCancel:
                        ok = run.planes == 0 && run.health <= 1 && Us(run.end - run.begin) < run.duration * 1000LL;
                        break;
                    case Action::LiveCancel:
                        if (run.cancelledAt != Clock::time_point{} && run.end >= run.cancelledAt) {
                            observed = Us(run.end - run.cancelledAt);
                        }
                        ok = run.planes == 1 && observed >= 0 && Us(run.end - run.begin) < run.duration * 1000LL;
                        break;
                    default: ok = run.planes == 1 && SUCCEEDED(run.hr); break;
                }
                Check(run, ok, "callback_count_hresult_or_deadline", 1, observed, "contract_met");
                run.ReleasePixels();
            }
        }
        for (Lane contender : Lanes) Exclusion(contender);

        // Keep the same HWND and its last target state while invalidating the old preview box.
        fixture_.Set(1, 0);
        auto& stale = Add({"resize_stale_box", Lane::PlaneBox, 0, 0, Action::StaleBox}, nullptr);
        stale.Invoke(api_, budget_);
        Check(stale, FAILED(stale.hr) && stale.planes == 0, "stale_box_must_fail_without_plane");
        stale.ReleasePixels();
    }

    void Exclusion(Lane contender) {
        Reset(0);
        auto& primary = Add({"mutex_primary", Lane::PlaneFull, 0, 0, Action::Hold}, &cards_[0]);
        auto& peer = Add({"mutex_contender", contender, 0}, &cards_[0]);
        std::exception_ptr error;
        std::jthread worker([&] {
            try {
                Apartment apartment;
                primary.Invoke(api_, budget_);
            } catch (...) { error = std::current_exception(); }
            primary.firstPlane.Set();
        });
        const bool ready = primary.firstPlane.Wait(ProbeDuration) && !primary.returned;
        if (ready) peer.Invoke(api_, budget_);
        worker.join();
        if (error) std::rethrow_exception(error);
        Check(primary, primary.planes == 1 && SUCCEEDED(primary.hr), "mutex_primary_frame_missing", 2);
        const bool overlap = ready && peer.begin >= primary.holdBegin && peer.begin < primary.holdEnd;
        log_.Check("mutex_overlap", peer.scene.name, 0, Name(contender), overlap ? "pass" : "incomplete",
            peer.hr, peer.health, peer.planes, Us(peer.end - peer.begin), ready ? Us(peer.begin - primary.holdBegin) : -1,
            overlap ? "contender_entered_during_hold" : "mutex_no_overlap");
        Require(overlap, "mutex_no_overlap", 2);
        const auto delta = Us(peer.end - primary.holdEnd);
        const bool rejected = FAILED(peer.hr) && peer.planes == 0 && delta <= 0;
        const bool serialized = SUCCEEDED(peer.hr) && peer.planes == 1 && peer.firstArrival >= primary.holdEnd;
        Check(peer, rejected || serialized, "no_same_window_exclusion", 1, delta,
            rejected ? "rejected_before_release" : "serialized_after_release");
        primary.ReleasePixels();
        peer.ReleasePixels();

        auto& retry = Add({"mutex_retry", contender, 0}, &cards_[0]);
        retry.Invoke(api_, budget_);
        Check(retry, SUCCEEDED(retry.hr) && retry.planes == 1, "mutex_retry_frame_missing");
        retry.ReleasePixels();
    }

    void Measure(size_t scene, Lane lane, int round, size_t count, UINT interval) {
        Reset(scene);
        const auto duration = static_cast<UINT>((std::max)(3500ULL, 2500ULL + 2ULL * (count + 1) * interval));
        auto& run = Add({"sample_lane", lane, scene, round, Action::Collect, count + 1, interval, duration},
            &cards_[scene]);
        run.Invoke(api_, budget_);
        log_.Trace(run);
        Check(run, SUCCEEDED(run.hr) && run.metrics.size() == count + 1, "sample_count_or_watch_hresult", 2);
        bool sequenceA{}, sequenceB{}, padded{};
        for (const auto& m : run.metrics) {
            sequenceA |= m.sequence == run.scene.firstSequence;
            sequenceB |= m.sequence == run.scene.firstSequence + 1;
            padded |= m.pitch > run.rowBytes;
        }
        if (count >= 8) {
            log_.Check("sequence_coverage", run.scene.name, round, Name(lane), sequenceA && sequenceB ? "pass" :
                "incomplete", run.hr, run.health, run.planes, Us(run.end - run.begin), -1,
                sequenceA && sequenceB ? "both_patterns" : (sequenceA ? "only_pattern_a" : "only_pattern_b"));
            Require(sequenceA && sequenceB, "two_pattern_sequences_not_observed", 2);
        }
        if (lane == Lane::PlaneBox) boxPadding_[scene] |= padded;
        if (lane == Lane::PlaneFull && scene == 1) oddPadding_ |= padded;
        run.ReleasePixels();
    }

    const Api& api_;
    const Budget& budget_;
    const Fixture& fixture_;
    const Log& log_;
    std::vector<std::unique_ptr<WatchRun>>& runs_;
    std::array<Cards, Scenes.size()> cards_;
    std::array<bool, Scenes.size()> boxPadding_{};
    bool oddPadding_{};
};

std::filesystem::path OutputDirectory() {
    std::array<wchar_t, 32768> path{};
    const auto count = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
    Require(count > 0 && count < path.size(), "executable_path");
    return std::filesystem::path(path.data()).parent_path();
}

UINT Parse(const wchar_t* value, UINT minimum, UINT maximum) {
    wchar_t* end{};
    const auto n = std::wcstoul(value, &end, 10);
    Require(end != value && !*end && n >= minimum && n <= maximum, "argument_range", 2);
    return static_cast<UINT>(n);
}

void Execute(const Log& log, const wchar_t* dll, const wchar_t* sha, UINT samples, UINT interval, UINT timeout) {
    Require(OnInputDesktop(), "input_desktop_required", 2);
    Require(SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2) != FALSE,
        "fixture_dpi_awareness", 2);
    Require(ProcessCpuUs() >= 0, "process_cpu_unavailable", 2);
    Budget budget((timeout - 5) * 1000);
    Apartment apartment;
    std::unique_ptr<Fixture> fixture;
    std::vector<std::unique_ptr<WatchRun>> runs;
    Api api(LocalDll(dll), sha, budget);
    constexpr UINT features = RcgScale | RcgCancel | RcgPerWindow | RcgWatch | RcgWatchBox | RcgWatchPlane;
    std::printf("RCG abi=%u features=0x%X max_pixels=%u max_side=%u max_targets=%u\n",
        api.info.abi, api.info.features, api.info.maxPixels, api.info.maxSide, api.info.maxTargets);
    Require(api.info.bytes == sizeof(RcgInfo) && api.info.abi == 2 && api.info.maxTargets >= 1 &&
        (api.info.features & features) == features, "rcg_v2_features_missing", 2);
    Require(api.plane && api.watch && api.watchBox, "watch_export_missing", 1);
    Require(api.info.maxSide >= UINT(Scenes[0].source.width) &&
        api.info.maxPixels >= UINT(Scenes[0].source.width * Scenes[0].source.height), "source_limits", 2);
    log.Check("query_v2", "", 0, "", "pass", S_OK, -1, -1, -1, -1, "watch_box_plane_available");
    fixture = std::make_unique<Fixture>();

    std::exception_ptr failure;
    Suite suite(api, budget, *fixture, log, runs);
    try { suite.Run(samples, interval); }
    catch (...) { failure = std::current_exception(); }

    const auto quietMs = (std::max)(200u, interval + 50);
    std::this_thread::sleep_for(std::chrono::milliseconds(quietMs));
    if (fixture->Owns()) api.close(fixture->Window());
    const bool unloaded = api.End();
    const bool destroyed = fixture->Stop();
    Require(unloaded && destroyed, "cleanup_unload_or_window_destroy");
    for (const auto& run : runs) {
        if (!run->unexpectedCallback) continue;
        log.Check("callback_guard", run->scene.name, run->plan.round, Name(run->plan.lane), "fail", run->hr,
            run->health, run->planes, Us(run->end - run->begin), -1, run->plan.test);
        throw Fault{"unexpected_or_late_callback", 1, run->hr};
    }
    log.Check("cleanup", "", 0, "", "pass", S_OK, -1, -1, -1, quietMs * 1000LL, "drained_closed_unloaded_destroyed");
    if (failure) std::rethrow_exception(failure);
}

} // namespace
} // namespace plane

int wmain(int argc, wchar_t** argv) {
    using namespace plane;
    if (argc != 7 || std::wstring_view(argv[1]) != L"--input-desktop") {
        std::fputs("Use Invoke-RcgPlane.ps1 -InputDesktop with a pinned local DLL.\n", stderr);
        return 2;
    }
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    try {
        const auto samples = Parse(argv[4], 1, 250);
        const auto interval = Parse(argv[5], 33, 2000);
        const auto timeout = Parse(argv[6], 20, 600);
        const Log log(OutputDirectory());
        try {
            Execute(log, argv[2], argv[3], samples, interval, timeout);
            log.Result("pass", S_OK, "complete");
            return 0;
        } catch (const Fault& error) {
            log.Result(error.exitCode == 2 ? "incomplete" : "fail", error.hr, error.detail);
            throw;
        } catch (...) {
            log.Result("fail", E_UNEXPECTED, "unexpected_exception");
            throw;
        }
    } catch (const Fault& error) {
        std::fprintf(stderr, "RCG Plane: %s (0x%08lX)\n", error.detail, static_cast<unsigned long>(error.hr));
        return error.exitCode;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "RCG Plane: %s\n", error.what());
    } catch (...) {
        std::fputs("RCG Plane: unexpected exception\n", stderr);
    }
    return 1;
}
