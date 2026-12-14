// DEBUG / HISTQ_PERF main-thread stall watchdog: logs every main queue hold of 100 ms or more as `main-stall <ms>`.
#if DEBUG || HISTQ_PERF
import Foundation

/// A dedicated thread keeps one ping in flight on the main queue, 16 ms apart: a ping that waits 100 ms or more to
/// run is logged as `main-stall <ms>` (`UITiming.mainStall`) when it runs. A ping sent after the thread's own 16 ms
/// sleep overslept by 50 ms or more is not logged: the machine was loaded, not the main thread.
enum MainStallWatchdog {
    /// Starts the watchdog thread; call once in `main()`, right after `UITiming.markLaunch()`. DEBUG
    /// `-HistqStallProbe <ms>` also blocks the main thread once for `<ms>`, about 2 s after launch (self-test).
    static func start() {
        let thread = Thread { watch() }
        thread.name = "com.math2it.histq.stall-watchdog"
        thread.qualityOfService = .userInteractive
        thread.start()
        #if DEBUG
        if let ms = AppState.launchFlag("-HistqStallProbe").flatMap(UInt32.init), ms > 0 {
            DispatchQueue.main.asyncAfter(deadline: .now() + 2) { usleep(ms * 1000) }
        }
        #endif
    }

    private static func watch() -> Never {
        let ran = DispatchSemaphore(value: 0)
        while true {
            let before = DispatchTime.now().uptimeNanoseconds
            usleep(16_000)
            let sent = DispatchTime.now().uptimeNanoseconds
            let overslept = sent &- before >= 66_000_000
            DispatchQueue.main.async {
                let ms = Double(DispatchTime.now().uptimeNanoseconds &- sent) / 1_000_000
                if ms >= 100, !overslept { UITiming.mainStall(ms: ms) }
                ran.signal()
            }
            ran.wait()
        }
    }
}
#endif
