using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using static UnityEngine.GraphicsBuffer;
namespace ProceduralRender.DrawOptimizer{
	[Serializable]
	public class DrawOptimizer{
		[Range(0,1000)] public float drawDistance = 100;
		public ComputeShader shader;
		public string cullKernelName = "Cull";
		//=========================
		// External Dependencies
		//=========================
		[HideInInspector] public Assets[] assets;
		[HideInInspector] public GraphicsBuffer transforms;
		//=========================
		// General
		//=========================
		[HideInInspector] public Mesh combinedMesh;
		[HideInInspector] public IndirectDrawIndexedArgs[] indirectData;
		[HideInInspector] public RenderParams[] renderParams;
		[HideInInspector] public GraphicsBuffer indirectBuffer;
		[HideInInspector] public GraphicsBuffer computeGlobals;
		[HideInInspector] public GraphicsBuffer frustumPlanes;
		[HideInInspector] public GraphicsBuffer geometricError;
		[HideInInspector] public GraphicsBuffer visibleOffsets;
		[HideInInspector] public GraphicsBuffer visibleCounters;
		[HideInInspector] public bool externalGeometricError;
		[HideInInspector] public int cullAndLODKernel => this.shader.FindKernel(this.cullKernelName);
		public void ProcessAssets(Assets[] assets,GraphicsBuffer geometricError=null){
			this.assets = assets;
			var assetCount = this.assets.Length;
			this.externalGeometricError = geometricError != null;
			this.indirectData = new IndirectDrawIndexedArgs[assetCount];
			this.renderParams = new RenderParams[assetCount];
			this.indirectBuffer = new(Target.IndirectArguments|Target.Structured,assetCount,IndirectDrawIndexedArgs.size){name = "DrawOptimizer.indirectBuffer"};
			this.geometricError = geometricError ?? new(Target.Structured,assetCount,sizeof(float)){name = "DrawOptimizer.geometricError"};
			var meshes = new CombineInstance[assetCount];
			var geometricErrorData = new float[assetCount];
			for(var index = 0;index < assetCount;index += 1){
				var mesh = meshes[index].mesh = assets[index].mesh.sharedMesh;
				if(!this.externalGeometricError){
					geometricErrorData[index] = mesh.bounds.extents.magnitude;
				}
				this.renderParams[index] = new(assets[index].material);
			}
			if(!this.externalGeometricError){this.geometricError.SetData(geometricErrorData);}
			this.combinedMesh = new();
			this.combinedMesh.CombineMeshes(meshes,false,false,false);
			for(var index = 0;index < this.indirectData.Length;index += 1){
				this.indirectData[index].indexCountPerInstance = this.combinedMesh.GetIndexCount(index);
				this.indirectData[index].startIndex = this.combinedMesh.GetIndexStart(index);
				this.indirectData[index].baseVertexIndex = this.combinedMesh.GetBaseVertex(index);
			}
		}
		public void SetupDispatches(GraphicsBuffer transforms,Bounds worldBounds){
			this.transforms = transforms;
			var baseInstance = (uint)this.transforms.count;
			var visibleOffsetsCount = this.transforms.count + (int)baseInstance;
			this.computeGlobals = new(Target.Constant,UsageFlags.LockBufferForWrite,1,Marshal.SizeOf<ComputeGlobals>()){name = "DrawOptimizer.globals"};
			this.frustumPlanes = new(Target.Structured,UsageFlags.LockBufferForWrite,6,Marshal.SizeOf<Plane>()){name = "DrawOptimizer.frustumPlanes"};
			this.visibleOffsets = new(Target.Structured,visibleOffsetsCount,sizeof(uint)){name = "DrawOptimizer.visibleOffsets"};
			this.visibleCounters = new(Target.Structured,this.indirectBuffer.count,sizeof(uint)){name = "DrawOptimizer.visibleOffsetCounters"};
			var kernel = this.cullAndLODKernel;
			this.shader.SetConstantBuffer("Globals",this.computeGlobals,0,Marshal.SizeOf<ComputeGlobals>());
			this.shader.SetBuffer(kernel,"frustumPlanes",this.frustumPlanes);
			this.shader.SetBuffer(kernel,"geometricError",this.geometricError);
			this.shader.SetBuffer(kernel,"transforms",this.transforms);
			this.shader.SetBuffer(kernel,"indirectBuffer",this.indirectBuffer);
			this.shader.SetBuffer(kernel,"visibleOffsets",this.visibleOffsets);
			this.shader.SetBuffer(kernel,"visibleCounters",this.visibleCounters);
			for(var index = 0;index < this.renderParams.Length;index += 1){
				this.renderParams[index].worldBounds = worldBounds;
				this.renderParams[index].material.SetBuffer("transforms",this.transforms);
				this.renderParams[index].material.SetBuffer("visibleOffsets",this.visibleOffsets);
				this.renderParams[index].receiveShadows = true;
				this.renderParams[index].shadowCastingMode = ShadowCastingMode.Off;
			}
		}
		public void DispatchCompute(){
			var camera = Camera.main;
			var globals = this.computeGlobals.LockBufferForWrite<ComputeGlobals>(0,this.computeGlobals.count).AsSpan();
			globals[0].cameraPosition = camera.transform.position;
			globals[0].drawDistance = this.drawDistance;
			this.computeGlobals.UnlockBufferAfterWrite<ComputeGlobals>(this.computeGlobals.count);
			var frustumPlanes = this.frustumPlanes.LockBufferForWrite<Plane>(0,this.frustumPlanes.count).AsSpan();
			GeometryUtility.CalculateFrustumPlanes(camera,frustumPlanes);
			this.frustumPlanes.UnlockBufferAfterWrite<Plane>(this.frustumPlanes.count);
			this.indirectBuffer.SetData(this.indirectData);
			this.visibleCounters.SetData(new int[this.visibleCounters.count]);
			this.shader.GetKernelThreadGroupSizes(this.cullAndLODKernel,out var threadsX,out var threadsY,out var threadsZ);
			for(var index = 0;index < this.assets.Length;index += 1){
				if(this.indirectData[index].instanceCount < 1){continue;}
				this.shader.SetInt("drawID",index);
				this.shader.SetInt("totalThreads",(int)this.indirectData[index].instanceCount);
				this.shader.Dispatch(this.cullAndLODKernel,Mathf.CeilToInt((float)this.indirectData[index].instanceCount / threadsX),(int)threadsY,(int)threadsZ);
			}
		}
		public void Cleanup(){
			this.indirectBuffer?.Release();
			if(!this.externalGeometricError){this.geometricError?.Release();}
			this.visibleOffsets?.Release();
			this.visibleCounters?.Release();
			this.computeGlobals?.Release();
			this.frustumPlanes?.Release();
		}
	}
	[Serializable]
	public class Assets{
		public MeshFilter mesh;
		public Material material;
	}
	public struct ComputeGlobals{
		public Vector3 cameraPosition;
		public float drawDistance;
	}
}