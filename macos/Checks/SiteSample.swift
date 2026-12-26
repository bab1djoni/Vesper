import AppKit
@preconcurrency import WebKit
@MainActor final class Probe:NSObject,WKNavigationDelegate,WKScriptMessageHandler {
 var primary: URL!
 var playback=false, picture=false
 var web: WKWebView!
 var window:NSWindow!
 let start=Date()
 let hosts=["kinoserial.online","muvanime.vip","sci-fi-online.vip"]
 func report(_ s:String) {print(Int(Date().timeIntervalSince(start)),s);fflush(stdout)}
 func run() throws {
 primary=URL(string:CommandLine.arguments[1])!
 let config=WKWebViewConfiguration()
 config.websiteDataStore = .nonPersistent()
 config.mediaTypesRequiringUserActionForPlayback=[]
 let bridge=config.userContentController
 bridge.add(self,contentWorld:.defaultClient,name:"clock")
 let folder=CommandLine.arguments[2]
 let js=try String(contentsOfFile:folder+"/player.js",encoding:.utf8)
 let dash=try String(contentsOfFile:folder+"/dash.js",encoding:.utf8)
 bridge.addUserScript(WKUserScript(source:dash,injectionTime:.atDocumentStart,forMainFrameOnly:false))
 bridge.addUserScript(WKUserScript(source:"const savedTrack=null,directVideo=false,resumeAt=0,initialVolume=0;\n"+js,injectionTime:.atDocumentStart,forMainFrameOnly:false,in:.defaultClient))
 let observe = """
 (() => {
   if (!['kinoserial.online','muvanime.vip','sci-fi-online.vip'].includes(location.hostname))return;
   const seen=new WeakSet();
   setInterval(()=>{
     const v=document.querySelector('video');
     if(!v||seen.has(v))return;
     seen.add(v);
     if(v.requestVideoFrameCallback){
        function frame(now,m) {
          if(m.mediaTime<0.6||m.presentedFrames<2||v.videoWidth===0||v.duration<120) v.requestVideoFrameCallback(frame);
          else window.webkit.messageHandlers.clock.postMessage({presented:[m.presentedFrames,m.mediaTime,v.videoWidth,v.videoHeight,v.duration]});
        }
        v.requestVideoFrameCallback(frame);
     }
   },200);
 })();
 """
 bridge.addUserScript(WKUserScript(source:observe,injectionTime:.atDocumentStart,forMainFrameOnly:false,in:.defaultClient))
 let rect=NSRect(x:0,y:0,width:900,height:600)
 window=NSWindow(contentRect:rect,styleMask:[.borderless],backing:.buffered,defer:false)
 web=WKWebView(frame:rect,configuration:config)
 window.contentView=web
 window.orderFrontRegardless()
 web.navigationDelegate=self
 web.load(URLRequest(url:primary,timeoutInterval:25))
 DispatchQueue.main.asyncAfter(deadline:.now()+42) { self.report("end, loading=\(self.web.isLoading)");exit(1) }
 }
 func webView(_ view:WKWebView,decidePolicyFor action:WKNavigationAction,decisionHandler:@escaping(WKNavigationActionPolicy)->Void) {
 guard let f=action.targetFrame,let u=action.request.url else {decisionHandler(.cancel);return}
 let ok=f.isMainFrame ? u==primary : u.absoluteString=="about:blank" || (u.scheme=="https" && hosts.contains(u.host ?? ""))
 report("navigation \(f.isMainFrame) \(u.host ?? "-") allowed=\(ok)");decisionHandler(ok ? .allow:.cancel)
 }
 func webView(_ view:WKWebView,decidePolicyFor response:WKNavigationResponse,decisionHandler:@escaping(WKNavigationResponsePolicy)->Void){
 report("response \(response.response.url?.host ?? "-") \((response.response as? HTTPURLResponse)?.statusCode ?? 0)")
 decisionHandler(.allow)
 }
 func webView(_ view:WKWebView,didFailProvisionalNavigation navigation:WKNavigation!,withError error:Error){report("failed provisional \((error as NSError).code)");exit(1)}
 func webView(_ view:WKWebView,didFail navigation:WKNavigation!,withError error:Error){report("failed \((error as NSError).code)");exit(1)}
 func webView(_ view:WKWebView,didFinish navigation:WKNavigation!){report("loaded")}
 func userContentController(_ controller:WKUserContentController,didReceive message:WKScriptMessage){
 if let x=message.body as? [String:Any],let state=x["state"] as? [Double],state.count==6 {
 if state[0]>0.5 && state[1]>120 && state[3]==0 && state[4]==0 && !playback { report("video \(state)");playback=true }
 }
 if let x=message.body as? [String:Any],let m=x["presented"] as? [Double] {
   report("presented \(m)");picture=true
 }
 if playback && picture { report("PASS");exit(0)
 }
 }
}
@main enum Main { @MainActor static func main() throws {
let app=NSApplication.shared
app.setActivationPolicy(.prohibited)
let probe=Probe()
try probe.run()
app.run()

}}

