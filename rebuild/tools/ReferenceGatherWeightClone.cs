// Bounded, launch-only Gather layer-weight clone probe (separate assembly).
//
// Question (docs/audit/GATHER_COMMIT_CAPTURE_PLAN.md section 4): does the
// weight that AnimatorLayerWeightCtr sets inside an Animator update affect
// that same update's composed pose?
//
// The live player is only read. A pure Transform copy of its skeleton receives
// a NEW Animator that shares the player's Avatar and its unmodified runtime
// controller, so Unity instantiates that controller's state-machine behaviours
// for the clone. Isolation is by construction and is checked every frame:
//   - the clone root has no parent, so PEAnimatorAudio_Human finds no PeEntity
//     and its gender stays 0, which disables every sound path;
//   - the clone has no AnimatorCtrl, so AnimatorEventSender falls back to
//     SendMessage(DontRequireReceiver) on a hierarchy with no receivers;
//   - AnimatorParamCtrl only writes the clone's own Animator parameters;
//   - the clone has no OnAnimatorIK handler, so the Base Layer IK pass sets no goals;
//   - fireEvents is false, so clip events never reach anything.
// The only drive is SetTrigger("Gather") on the clone; no gameplay input.
// The clone advances by ordinary engine updates (speed 1), so the fader's
// Time.deltaTime and the Animator's update delta are the same engine delta.
using System;
using System.IO;
using System.Text;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Globalization;
using UnityEngine;

namespace PeReference {
public sealed class PoseProbe : MonoBehaviour {
    const int MaxTransforms=512, Cycles=3, SettleFrames=90, CycleFrames=240, MaxSeconds=60;
    const long MaxBytes=64L*1024*1024;
    static PoseProbe instance;
    static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
    StreamWriter output;
    string arm,stop;
    FieldInfo playerField;
    Animator source,clone;
    GameObject root;
    Transform[] bones;
    string[] paths;
    Dictionary<int,bool> sourceBehaviours;
    float installed,started=-1;
    int cycle,cycleFrame,frames,fullBody=-1,preFrame=-1;
    long bytes;
    bool finished;
    string pre;

    public static void Install(){
        if(instance!=null)return;
        GameObject host=new GameObject("ReferenceGatherWeightClone");host.hideFlags=HideFlags.HideAndDontSave;
        DontDestroyOnLoad(host);instance=host.AddComponent<PoseProbe>();
        try{instance.Configure();}catch{Destroy(host);throw;}
    }
    void Configure(){
        string path=Environment.GetEnvironmentVariable("PE_POSE_OUTPUT");arm=Environment.GetEnvironmentVariable("PE_POSE_ARM");
        stop=Environment.GetEnvironmentVariable("PE_POSE_STOP");
        foreach(string p in new string[]{path,arm,stop})if(String.IsNullOrEmpty(p)||!Path.IsPathRooted(p))throw new ArgumentException("Absolute probe paths required");
        foreach(Assembly assembly in AppDomain.CurrentDomain.GetAssemblies()){
            Type t=assembly.GetType("Pathea.MainPlayerCmpt",false);
            if(t!=null){playerField=t.GetField("gMainPlayer",BindingFlags.Public|BindingFlags.Static);break;}
        }
        if(playerField==null)throw new InvalidOperationException("Player read API unavailable");
        output=new StreamWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read),new UTF8Encoding(false));
        installed=Time.realtimeSinceStartup;
        Write("{\"type\":\"header\",\"schema\":\"pe-gather-weight-clone-1\",\"unity\":"+Q(Application.unityVersion)+
              ",\"probeSourceSha256\":"+Q(Environment.GetEnvironmentVariable("PE_GATHER_PROBE_SHA256"))+
              ",\"cycles\":"+Cycles+",\"settleFrames\":"+SettleFrames+",\"cycleFrames\":"+CycleFrames+
              ",\"maxSeconds\":"+MaxSeconds+",\"maxBytes\":"+MaxBytes+",\"deltaDomain\":\"engine-ordinary-update\"}");
        StartCoroutine(Capture());
    }
    IEnumerator Capture(){
        while(!finished){yield return new WaitForEndOfFrame();try{Tick();}catch(Exception e){Console.Error.WriteLine("[gather-weight-clone] "+e);Finish("error",e.ToString());}}
    }
    static object Read(object c,string name){
        if(c==null)return null;Type t=c.GetType();int b=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly;
        for(;t!=null;t=t.BaseType){
            FieldInfo f=t.GetField(name,b);if(f!=null)return f.GetValue(c);
            PropertyInfo p=t.GetProperty(name,b);if(p!=null)return p.GetValue(c,null);
        }
        return null;
    }
    // Ordinary MonoBehaviour Update precedes the Normal-mode Animator update in
    // Unity's player loop: this is the weight the behaviours start from.
    void Update(){
        if(finished||clone==null)return;
        preFrame=Time.frameCount;
        pre="{\"frame\":"+Time.frameCount+",\"deltaTime\":"+N(Time.deltaTime,"pre.deltaTime")+
            ",\"timeScale\":"+N(Time.timeScale,"pre.timeScale")+",\"weights\":"+Weights()+"}";
    }
    void Tick(){
        if(File.Exists(stop)){Finish("stop-file",null);return;}
        float now=Time.realtimeSinceStartup;
        if(started<0&&now-installed>=900){Finish("arm-timeout",null);return;}
        if(started>=0&&now-started>=MaxSeconds){Finish("time-limit",null);return;}
        if(clone==null){if(File.Exists(arm)&&FindSource()){started=now;CreateClone();}return;}
        AssertIsolated();
        if(preFrame!=Time.frameCount)throw new InvalidOperationException("Missing same-frame pre-update sample");
        bool trigger=false;
        if(cycleFrame==SettleFrames){clone.SetTrigger("Gather");trigger=true;}
        WriteFrame(trigger);frames++;cycleFrame++;
        if(cycleFrame==SettleFrames+CycleFrames){cycle++;cycleFrame=0;if(cycle==Cycles)Finish("complete",null);}
    }
    bool FindSource(){
        Component player=playerField.GetValue(null) as Component;if(player==null)return false;
        Transform model=Read(player.GetComponent("BiologyViewCmpt"),"modelTrans") as Transform;if(model==null)return false;
        if(Convert.ToString(Read(player.GetComponent("CommonCmpt"),"sex"))!="Female")throw new InvalidOperationException("Female player required");
        Animator found=null;
        foreach(Animator a in model.GetComponentsInChildren<Animator>(true)){
            if(!a.enabled||!a.gameObject.activeInHierarchy||a.avatar==null||a.avatar.name!="FemaleAvatar"||!a.isHuman)continue;
            if(found!=null)throw new InvalidOperationException("Ambiguous source Animator");found=a;
        }
        if(found==null)return false;
        if(found.runtimeAnimatorController==null||found.runtimeAnimatorController.name!="FemaleAnimator2")throw new InvalidOperationException("Wrong source controller");
        source=found;return true;
    }
    void CreateClone(){
        Transform[] s=source.transform.GetComponentsInChildren<Transform>(true);
        if(s.Length<2||s.Length>MaxTransforms||s[0]!=source.transform)throw new InvalidOperationException("Source skeleton bound/order");
        sourceBehaviours=new Dictionary<int,bool>();
        foreach(StateMachineBehaviour b in source.GetBehaviours<StateMachineBehaviour>())sourceBehaviours[b.GetInstanceID()]=true;
        root=new GameObject("ReferenceGatherWeightClone_Root");root.hideFlags=HideFlags.HideAndDontSave;
        root.SetActive(false);DontDestroyOnLoad(root);
        bones=new Transform[s.Length];paths=new string[s.Length];
        Dictionary<Transform,int> map=new Dictionary<Transform,int>();Dictionary<string,bool> unique=new Dictionary<string,bool>();
        for(int i=0;i<s.Length;i++){
            Transform t;int parent;
            if(i==0){t=root.transform;paths[i]="";}
            else{
                if(!map.TryGetValue(s[i].parent,out parent))throw new InvalidOperationException("Source parent order");
                GameObject child=new GameObject(s[i].name);child.hideFlags=HideFlags.HideAndDontSave;t=child.transform;t.parent=bones[parent];
                paths[i]=paths[parent].Length==0?s[i].name:paths[parent]+"/"+s[i].name;
                t.localPosition=s[i].localPosition;t.localRotation=s[i].localRotation;t.localScale=s[i].localScale;
            }
            if(unique.ContainsKey(paths[i]))throw new InvalidOperationException("Duplicate source path");
            unique[paths[i]]=true;bones[i]=t;map.Add(s[i],i);
        }
        if(root.transform.parent!=null)throw new InvalidOperationException("Clone root must be parentless");
        clone=root.AddComponent<Animator>();
        clone.avatar=source.avatar;clone.fireEvents=false;clone.applyRootMotion=false;
        clone.cullingMode=AnimatorCullingMode.AlwaysAnimate;clone.updateMode=AnimatorUpdateMode.Normal;clone.speed=1;
        // Shared, unmodified controller: Unity binds per-Animator behaviour instances.
        clone.runtimeAnimatorController=source.runtimeAnimatorController;
        root.SetActive(true);clone.Rebind();
        for(int i=0;i<clone.layerCount;i++)if(clone.GetLayerName(i)=="FullBody"){if(fullBody>=0)throw new InvalidOperationException("Duplicate FullBody");fullBody=i;}
        if(fullBody<0)throw new InvalidOperationException("FullBody layer absent");
        AssertIsolated();
        StringBuilder r=new StringBuilder("{\"type\":\"cloneReady\",\"frame\":").Append(Time.frameCount)
            .Append(",\"sourceController\":").Append(Q(source.runtimeAnimatorController.name))
            .Append(",\"avatar\":").Append(Q(source.avatar.name)).Append(",\"bones\":").Append(bones.Length)
            .Append(",\"fullBodyLayer\":").Append(fullBody).Append(",\"layers\":[");
        for(int i=0;i<clone.layerCount;i++){if(i!=0)r.Append(',');r.Append(Q(clone.GetLayerName(i)));}
        r.Append("],\"sourceBehaviourInstances\":").Append(sourceBehaviours.Count).Append(",\"cloneBehaviours\":{");
        Dictionary<string,int> types=new Dictionary<string,int>();
        foreach(StateMachineBehaviour sb in clone.GetBehaviours<StateMachineBehaviour>()){string n=sb.GetType().FullName;int c;types.TryGetValue(n,out c);types[n]=c+1;}
        bool first=true;foreach(KeyValuePair<string,int> kv in types){if(!first)r.Append(',');first=false;r.Append(Q(kv.Key)).Append(':').Append(kv.Value);}
        r.Append("},\"paths\":[");
        for(int i=0;i<paths.Length;i++){if(i!=0)r.Append(',');r.Append(Q(paths[i]));}
        Write(r.Append("]}").ToString());
    }
    // Fails closed if any isolation premise changes; recorded per frame implicitly.
    void AssertIsolated(){
        if(root==null||clone==null||root.transform.parent!=null||clone.runtimeAnimatorController!=source.runtimeAnimatorController||
           clone.fireEvents||clone.applyRootMotion||clone.speed!=1)throw new InvalidOperationException("Clone configuration changed");
        foreach(Transform t in bones)foreach(Component c in t.GetComponents<Component>())
            if(!(c is Transform)&&c!=clone)throw new InvalidOperationException("Nonpure clone component");
        StateMachineBehaviour[] mine=clone.GetBehaviours<StateMachineBehaviour>();
        if(mine.Length==0)throw new InvalidOperationException("Clone has no behaviour instances");
        foreach(StateMachineBehaviour b in mine){
            if(sourceBehaviours.ContainsKey(b.GetInstanceID()))throw new InvalidOperationException("Behaviour instance shared with live player");
            string n=b.GetType().Name;
            if(n=="AnimatorEventSender"&&Read(b,"m_AnimCtrl") as UnityEngine.Object!=null)throw new InvalidOperationException("Event sender bound to an AnimatorCtrl");
            if(n=="PEAnimatorAudio_Human"&&Convert.ToInt32(Read(b,"m_Gender"))!=0)throw new InvalidOperationException("Audio behaviour resolved a gender");
        }
    }
    string Weights(){
        StringBuilder b=new StringBuilder("[");
        for(int i=0;i<clone.layerCount;i++){if(i!=0)b.Append(',');b.Append(N(clone.GetLayerWeight(i),"weight"+i));}
        return b.Append(']').ToString();
    }
    void WriteFrame(bool trigger){
        StringBuilder b=new StringBuilder("{\"type\":\"frame\",\"frame\":").Append(Time.frameCount)
            .Append(",\"cycle\":").Append(cycle).Append(",\"cycleFrame\":").Append(cycleFrame)
            .Append(",\"triggerSetAfterSample\":").Append(trigger?"true":"false")
            .Append(",\"deltaTime\":").Append(N(Time.deltaTime,"deltaTime")).Append(",\"timeScale\":").Append(N(Time.timeScale,"timeScale"))
            .Append(",\"pre\":").Append(pre).Append(",\"layers\":[");
        for(int i=0;i<clone.layerCount;i++){
            if(i!=0)b.Append(',');AnimatorStateInfo s=clone.GetCurrentAnimatorStateInfo(i),n=clone.GetNextAnimatorStateInfo(i);
            bool transition=clone.IsInTransition(i);
            b.Append("{\"weight\":").Append(N(clone.GetLayerWeight(i),"layer"+i+".weight"))
             .Append(",\"state\":").Append(s.fullPathHash).Append(",\"normalizedTime\":").Append(N(s.normalizedTime,"layer"+i+".time"))
             .Append(",\"inTransition\":").Append(transition?"true":"false");
            if(transition){
                b.Append(",\"nextState\":").Append(n.fullPathHash).Append(",\"nextNormalizedTime\":").Append(N(n.normalizedTime,"layer"+i+".nextTime"))
                 .Append(",\"transitionNormalizedTime\":").Append(N(clone.GetAnimatorTransitionInfo(i).normalizedTime,"layer"+i+".transition"));
            }
            b.Append('}');
        }
        b.Append("],\"model\":[");Matrix4x4 inverse=root.transform.worldToLocalMatrix;
        for(int i=0;i<bones.Length;i++){if(i!=0)b.Append(',');b.Append(Matrix(inverse*bones[i].localToWorldMatrix,"bone"+i));}
        Write(b.Append("]}").ToString());
    }
    static string Q(string s){if(s==null)return "null";return "\""+s.Replace("\\","\\\\").Replace("\"","\\\"").Replace("\n","\\n").Replace("\r","\\r").Replace("\t","\\t")+"\"";}
    static string N(float x,string context){
        if(Single.IsNaN(x)||Single.IsInfinity(x))throw new InvalidOperationException("Nonfinite "+context);
        return x.ToString("R",Inv);
    }
    static string Matrix(Matrix4x4 m,string context){StringBuilder b=new StringBuilder("[");for(int r=0;r<4;r++)for(int c=0;c<4;c++){if(r!=0||c!=0)b.Append(',');b.Append(N(m[r,c],context));}return b.Append(']').ToString();}
    void Write(string row){long count=Encoding.UTF8.GetByteCount(row)+1;if(bytes+count>MaxBytes)throw new InvalidOperationException("Output byte limit");output.WriteLine(row);output.Flush();bytes+=count;}
    void Finish(string reason,string error){
        if(finished)return;finished=true;
        // Stop evaluating; the inactive clone stays referenced until process exit.
        if(clone!=null)clone.enabled=false;if(root!=null)root.SetActive(false);
        if(output!=null){try{Write("{\"type\":\"end\",\"reason\":"+Q(reason)+",\"frames\":"+frames+",\"error\":"+Q(error)+"}");}finally{output.Dispose();output=null;}}
    }
    void OnApplicationQuit(){Finish("application-quit",null);}
}
}
