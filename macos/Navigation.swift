import SwiftUI
import AppKit

struct BackGesture: View {
    let allowed: Bool
    let back: () -> Void
    @State private var progress: CGFloat = 0
    @Environment(\.accessibilityReduceMotion) private var reducedMotion

    var body: some View {
        PageBack(allowed:allowed,back:back,progress:{progress=$0})
            .overlay(alignment:.leading) {
                if allowed && progress>0 {
                    let fraction=min(1,progress*2)
                    let ready=fraction>=1
                    ZStack {
                        Circle().fill(ready ? Color.lilac : Color.panel)
                        Circle().strokeBorder(.white.opacity(0.16))
                        Circle().trim(from:0,to:fraction).stroke(Color.lilac,style:StrokeStyle(lineWidth:2,lineCap:.round))
                            .rotationEffect(.degrees(-90))
                        Image(systemName:"arrow.left").font(.system(size:20,weight:.bold))
                            .foregroundStyle(ready ? Color.dusk : Color.white)
                    }.frame(width:42,height:42)
                        .shadow(color:.black.opacity(0.36),radius:8,y:3)
                        .offset(x:reducedMotion ? 10 : -42+fraction*52+max(0,progress-0.5)*10)
                        .opacity(min(1,progress*8))
                }
            }.allowsHitTesting(false).accessibilityHidden(true)
    }
}

/// Only handle navigation over the detail page. Horizontal strips keep their own scrolling.
struct PageBack: NSViewRepresentable {
    let allowed: Bool
    let back: () -> Void

    var progress: (CGFloat)->Void = {_ in}
    func makeNSView(context: Context) -> SwipeView { SwipeView() }
    func updateNSView(_ view: SwipeView, context: Context) {
        view.goBack = allowed ? back : nil
        view.progress = progress
    }
    static func dismantleNSView(_ view: SwipeView, coordinator: ()) { view.removeMonitor() }

    final class SwipeView: NSView {
        var goBack: (() -> Void)?
        var progress: (CGFloat)->Void = {_ in}
        private var cancelled=false
        private var monitor: Any?
        private var decided = false

        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        override func viewDidMoveToWindow() {
            if let monitor {NSEvent.removeMonitor(monitor);self.monitor=nil}
            guard window != nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: [.scrollWheel, .swipe]) { [weak self] event in
                guard let self, self.accept(event) else { return event }
                return nil
            }
        }
        func removeMonitor() {
            if let monitor { NSEvent.removeMonitor(monitor) }
            monitor = nil
            goBack = nil
        }
        func overStrip(_ point: NSPoint) -> Bool {
            guard let root=window?.contentView else {return false}
            var view=root.hitTest(root.superview?.convert(point,from:nil) ?? point)
            while let current=view {
                if let scroll=current as? NSScrollView,let doc=scroll.documentView,
                   doc.frame.width>scroll.contentSize.width+1 {return true}
                view=current.superview
            }
            return false
        }
        func track(_ amount:CGFloat, _ phase:NSEvent.Phase, _ complete:Bool) {
            if phase == .began {cancelled=false}
            if phase == .cancelled {cancelled=true}
            progress(complete ? 0 : max(0,min(1,amount)))
            if complete && !cancelled && amount>=0.5 {goBack?()}
        }
        func accept(_ event:NSEvent) -> Bool {
            guard let window,event.window===window,window.attachedSheet==nil,goBack != nil else {return false}
            if event.type == .swipe {
                guard event.deltaX>0,!overStrip(event.locationInWindow) else {return false}
                goBack?()
                return true
            }
            guard event.hasPreciseScrollingDeltas,event.momentumPhase.isEmpty,
                  NSEvent.isSwipeTrackingFromScrollEventsEnabled else {return false}
            if event.phase == .began {decided=false}
            guard !decided,event.phase == .began || event.phase == .changed else {return false}
            let x=event.scrollingDeltaX,y=event.scrollingDeltaY
            guard abs(x)+abs(y)>0 else {return false}
            decided=true
            guard x>abs(y)*1.5,!overStrip(event.locationInWindow) else {return false}
            cancelled=false
            event.trackSwipeEvent(options:[.lockDirection,.clampGestureAmount],
                                  dampenAmountThresholdMin:0,max:1) { [weak self] amount,phase,complete,stop in
                guard let self else {stop.pointee=true;return}
                guard self.goBack != nil else {self.progress(0);stop.pointee=true;return}
                self.track(amount, phase, complete)
            }
            return true
        }
    }
}
