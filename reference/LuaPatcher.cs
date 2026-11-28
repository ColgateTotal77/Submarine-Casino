using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Barotrauma.LuaCs.Compatibility;
using FluentResults;
using HarmonyLib;
using MoonSharp.Interpreter;
using Sigil;
using Sigil.NonGeneric;

namespace Barotrauma.LuaCs;

public class LuaPatcherService : ILuaPatcher, IReusableService, IService, IDisposable
{
	private class LuaCsHookCallback
	{
		public string name;

		public string hookName;

		public LuaCsFunc func;

		public LuaCsHookCallback(string name, string hookName, LuaCsFunc func)
		{
			this.name = name;
			this.hookName = hookName;
			this.func = func;
		}
	}

	private class LuaCsPatch
	{
		public string Identifier { get; set; }

		public LuaCsPatchFunc PatchFunc { get; set; }
	}

	private class PatchedMethod
	{
		public MethodInfo HarmonyPrefixMethod { get; }

		public MethodInfo HarmonyPostfixMethod { get; }

		public Dictionary<string, LuaCsPatch> Prefixes { get; }

		public Dictionary<string, LuaCsPatch> Postfixes { get; }

		public PatchedMethod(MethodInfo harmonyPrefix, MethodInfo harmonyPostfix)
		{
			HarmonyPrefixMethod = harmonyPrefix;
			HarmonyPostfixMethod = harmonyPostfix;
			Prefixes = new Dictionary<string, LuaCsPatch>();
			Postfixes = new Dictionary<string, LuaCsPatch>();
		}

		public IEnumerator<LuaCsPatch> GetPrefixEnumerator()
		{
			return Prefixes.Values.GetEnumerator();
		}

		public IEnumerator<LuaCsPatch> GetPostfixEnumerator()
		{
			return Postfixes.Values.GetEnumerator();
		}
	}

	public class ParameterTable
	{
		private readonly Dictionary<string, object> parameters;

		private bool returnValueModified;

		private object returnValue;

		public object this[string paramName]
		{
			get
			{
				if (ModifiedParameters.TryGetValue(paramName, out var value))
				{
					return value;
				}
				return OriginalParameters[paramName];
			}
			set
			{
				ModifiedParameters[paramName] = value;
			}
		}

		public object OriginalReturnValue { get; private set; }

		public object ReturnValue
		{
			get
			{
				if (returnValueModified)
				{
					return returnValue;
				}
				return OriginalReturnValue;
			}
			set
			{
				returnValueModified = true;
				returnValue = value;
			}
		}

		public bool PreventExecution { get; set; }

		public Dictionary<string, object> OriginalParameters => parameters;

		[MoonSharpHidden]
		public Dictionary<string, object> ModifiedParameters { get; } = new Dictionary<string, object>();

		public ParameterTable(Dictionary<string, object> dict)
		{
			parameters = dict;
		}
	}

	private struct MethodKey : IEquatable<MethodKey>
	{
		public ModuleHandle ModuleHandle { get; set; }

		public int MetadataToken { get; set; }

		public override bool Equals(object obj)
		{
			if (obj is MethodKey other)
			{
				return Equals(other);
			}
			return false;
		}

		public bool Equals(MethodKey other)
		{
			if (ModuleHandle.Equals(other.ModuleHandle))
			{
				return MetadataToken == other.MetadataToken;
			}
			return false;
		}

		public override int GetHashCode()
		{
			return HashCode.Combine(ModuleHandle, MetadataToken);
		}

		public static bool operator ==(MethodKey left, MethodKey right)
		{
			return left.Equals(right);
		}

		public static bool operator !=(MethodKey left, MethodKey right)
		{
			return !(left == right);
		}

		public static MethodKey Create(MethodBase method)
		{
			return new MethodKey
			{
				ModuleHandle = method.Module.ModuleHandle,
				MetadataToken = method.MetadataToken
			};
		}
	}

	private class DynamicParameterMapping
	{
		public string ParameterName { get; set; }

		public Type OriginalMethodParamType { get; set; }

		public Type HarmonyPatchParamType { get; set; }

		public DynamicParameterMapping(string name, Type originalMethodParamType, Type harmonyPatchParamType)
		{
			ParameterName = name;
			OriginalMethodParamType = originalMethodParamType;
			HarmonyPatchParamType = harmonyPatchParamType;
		}
	}

	private static LuaPatcherService instance;

	private Dictionary<long, HashSet<(string, Barotrauma.LuaCsPatch)>> compatHookPrefixMethods = new Dictionary<long, HashSet<(string, Barotrauma.LuaCsPatch)>>();

	private Dictionary<long, HashSet<(string, Barotrauma.LuaCsPatch)>> compatHookPostfixMethods = new Dictionary<long, HashSet<(string, Barotrauma.LuaCsPatch)>>();

	private static MethodInfo _miHookLuaCsPatchPrefix = typeof(LuaPatcherService).GetMethod("HookLuaCsPatchPrefix", BindingFlags.Static | BindingFlags.NonPublic);

	private static MethodInfo _miHookLuaCsPatchPostfix = typeof(LuaPatcherService).GetMethod("HookLuaCsPatchPostfix", BindingFlags.Static | BindingFlags.NonPublic);

	private static MethodInfo _miHookLuaCsPatchRetPrefix = typeof(LuaPatcherService).GetMethod("HookLuaCsPatchRetPrefix", BindingFlags.Static | BindingFlags.NonPublic);

	private static MethodInfo _miHookLuaCsPatchRetPostfix = typeof(LuaPatcherService).GetMethod("HookLuaCsPatchRetPostfix", BindingFlags.Static | BindingFlags.NonPublic);

	private static readonly string[] prohibitedHooks = new string[3] { "Barotrauma.Lua", "Barotrauma.Cs", "Barotrauma.ContentPackageManager" };

	private Harmony harmony;

	private Lazy<ModuleBuilder> patchModuleBuilder;

	private readonly Dictionary<MethodKey, PatchedMethod> registeredPatches = new Dictionary<MethodKey, PatchedMethod>();

	private static readonly Regex InvalidIdentifierCharsRegex = new Regex("[^\\w\\d]", RegexOptions.Compiled);

	private const string FIELD_LUACS = "LuaCs";

	public bool IsDisposed { get; private set; }

	private static void _hookLuaCsPatch(MethodBase __originalMethod, object[] __args, object __instance, out object result, ILuaCsHook.HookMethodType hookType)
	{
		result = null;
		try
		{
			long key = __originalMethod.MethodHandle.GetFunctionPointer();
			HashSet<(string, Barotrauma.LuaCsPatch)> value = null;
			switch (hookType)
			{
			case ILuaCsHook.HookMethodType.Before:
				instance.compatHookPrefixMethods.TryGetValue(key, out value);
				break;
			case ILuaCsHook.HookMethodType.After:
				instance.compatHookPostfixMethods.TryGetValue(key, out value);
				break;
			default:
				throw new ArgumentException("Invalid HookMethodType enum value.", "hookType");
			}
			if (value == null)
			{
				return;
			}
			ParameterInfo[] parameters = __originalMethod.GetParameters();
			Dictionary<string, object> dictionary = new Dictionary<string, object>();
			for (int i = 0; i < parameters.Length; i++)
			{
				dictionary.Add(parameters[i].Name, __args[i]);
			}
			foreach (var item in value)
			{
				object obj = item.Item2(__instance, dictionary);
				if (obj == null)
				{
					continue;
				}
				if (obj is DynValue dynValue)
				{
					if (!dynValue.IsNil())
					{
						if (__originalMethod is MethodInfo methodInfo && methodInfo.ReturnType != typeof(void))
						{
							result = dynValue.ToObject(methodInfo.ReturnType);
						}
						else
						{
							result = dynValue.ToObject();
						}
					}
				}
				else
				{
					result = obj;
				}
			}
		}
		catch (Exception ex)
		{
			LuaCsLogger.LogError("Error in " + __originalMethod.Name + ":", LuaCsMessageOrigin.Unknown);
			LuaCsLogger.HandleException(ex, LuaCsMessageOrigin.Unknown);
		}
	}

	private static bool HookLuaCsPatchPrefix(MethodBase __originalMethod, object[] __args, object __instance)
	{
		_hookLuaCsPatch(__originalMethod, __args, __instance, out var result, ILuaCsHook.HookMethodType.Before);
		return result == null;
	}

	private static void HookLuaCsPatchPostfix(MethodBase __originalMethod, object[] __args, object __instance)
	{
		_hookLuaCsPatch(__originalMethod, __args, __instance, out var _, ILuaCsHook.HookMethodType.After);
	}

	private static bool HookLuaCsPatchRetPrefix(MethodBase __originalMethod, object[] __args, ref object __result, object __instance)
	{
		_hookLuaCsPatch(__originalMethod, __args, __instance, out var result, ILuaCsHook.HookMethodType.Before);
		if (result != null)
		{
			__result = result;
			return false;
		}
		return true;
	}

	private static void HookLuaCsPatchRetPostfix(MethodBase __originalMethod, object[] __args, ref object __result, object __instance)
	{
		_hookLuaCsPatch(__originalMethod, __args, __instance, out var result, ILuaCsHook.HookMethodType.After);
		if (result != null)
		{
			__result = result;
		}
	}

	public void HookMethod(string identifier, MethodBase method, Barotrauma.LuaCsPatch patch, ILuaCsHook.HookMethodType hookType = ILuaCsHook.HookMethodType.Before, IAssemblyPlugin owner = null)
	{
		if (identifier == null || method == null || patch == null)
		{
			LuaCsLogger.HandleException(new ArgumentNullException("Identifier, Method and Patch arguments must not be null."), LuaCsMessageOrigin.Unknown);
			return;
		}
		ValidatePatchTarget(method);
		long key = method.MethodHandle.GetFunctionPointer();
		Patches patchInfo = Harmony.GetPatchInfo(method);
		switch (hookType)
		{
		case ILuaCsHook.HookMethodType.Before:
		{
			if (method is MethodInfo methodInfo2 && methodInfo2.ReturnType != typeof(void))
			{
				if (patchInfo == null || patchInfo.Prefixes == null || patchInfo.Prefixes.Find((Patch patch2) => patch2.PatchMethod == _miHookLuaCsPatchRetPrefix) == null)
				{
					harmony.Patch(method, new HarmonyMethod(_miHookLuaCsPatchRetPrefix));
				}
			}
			else if (patchInfo == null || patchInfo.Prefixes == null || patchInfo.Prefixes.Find((Patch patch2) => patch2.PatchMethod == _miHookLuaCsPatchPrefix) == null)
			{
				harmony.Patch(method, new HarmonyMethod(_miHookLuaCsPatchPrefix));
			}
			if (compatHookPrefixMethods.TryGetValue(key, out var value2))
			{
				if (identifier != "")
				{
					value2.RemoveWhere(((string, Barotrauma.LuaCsPatch) tuple) => tuple.Item1 == identifier);
				}
				value2.Add((identifier, patch));
			}
			else if (patch != null)
			{
				compatHookPrefixMethods.Add(key, new HashSet<(string, Barotrauma.LuaCsPatch)> { (identifier, patch) });
			}
			break;
		}
		case ILuaCsHook.HookMethodType.After:
		{
			if (method is MethodInfo methodInfo && methodInfo.ReturnType != typeof(void))
			{
				if (patchInfo == null || patchInfo.Postfixes == null || patchInfo.Postfixes.Find((Patch patch2) => patch2.PatchMethod == _miHookLuaCsPatchRetPostfix) == null)
				{
					harmony.Patch(method, null, new HarmonyMethod(_miHookLuaCsPatchRetPostfix));
				}
			}
			else if (patchInfo == null || patchInfo.Postfixes == null || patchInfo.Postfixes.Find((Patch patch2) => patch2.PatchMethod == _miHookLuaCsPatchPostfix) == null)
			{
				harmony.Patch(method, null, new HarmonyMethod(_miHookLuaCsPatchPostfix));
			}
			if (compatHookPostfixMethods.TryGetValue(key, out var value))
			{
				if (identifier != "")
				{
					value.RemoveWhere(((string, Barotrauma.LuaCsPatch) tuple) => tuple.Item1 == identifier);
				}
				value.Add((identifier, patch));
			}
			else if (patch != null)
			{
				compatHookPostfixMethods.Add(key, new HashSet<(string, Barotrauma.LuaCsPatch)> { (identifier, patch) });
			}
			break;
		}
		}
	}

	public void HookMethod(string identifier, string className, string methodName, string[] parameterNames, Barotrauma.LuaCsPatch patch, ILuaCsHook.HookMethodType hookMethodType = ILuaCsHook.HookMethodType.Before)
	{
		MethodBase methodBase = ResolveMethod(className, methodName, parameterNames);
		if (!(methodBase == null))
		{
			if (methodBase.GetParameters().Any((ParameterInfo x) => x.ParameterType.IsByRef))
			{
				throw new InvalidOperationException("HookMethod doesn't support ByRef parameters; use Patch instead.");
			}
			HookMethod(identifier, methodBase, patch, hookMethodType);
		}
	}

	public void HookMethod(string identifier, string className, string methodName, Barotrauma.LuaCsPatch patch, ILuaCsHook.HookMethodType hookMethodType = ILuaCsHook.HookMethodType.Before)
	{
		HookMethod(identifier, className, methodName, null, patch, hookMethodType);
	}

	public void HookMethod(string className, string methodName, Barotrauma.LuaCsPatch patch, ILuaCsHook.HookMethodType hookMethodType = ILuaCsHook.HookMethodType.Before)
	{
		HookMethod("", className, methodName, null, patch, hookMethodType);
	}

	public void HookMethod(string className, string methodName, string[] parameterNames, Barotrauma.LuaCsPatch patch, ILuaCsHook.HookMethodType hookMethodType = ILuaCsHook.HookMethodType.Before)
	{
		HookMethod("", className, methodName, parameterNames, patch, hookMethodType);
	}

	public void UnhookMethod(string identifier, MethodBase method, ILuaCsHook.HookMethodType hookType = ILuaCsHook.HookMethodType.Before)
	{
		long key = method.MethodHandle.GetFunctionPointer();
		Dictionary<long, HashSet<(string, Barotrauma.LuaCsPatch)>> dictionary = hookType switch
		{
			ILuaCsHook.HookMethodType.Before => compatHookPrefixMethods, 
			ILuaCsHook.HookMethodType.After => compatHookPostfixMethods, 
			_ => throw null, 
		};
		if (dictionary.ContainsKey(key))
		{
			dictionary[key]?.RemoveWhere(((string, Barotrauma.LuaCsPatch) t) => t.Item1 == identifier);
		}
	}

	protected void UnhookMethod(string identifier, string className, string methodName, string[] parameterNames, ILuaCsHook.HookMethodType hookType = ILuaCsHook.HookMethodType.Before)
	{
		MethodBase methodBase = ResolveMethod(className, methodName, parameterNames);
		if (!(methodBase == null))
		{
			UnhookMethod(identifier, methodBase, hookType);
		}
	}

	public LuaPatcherService()
	{
		instance = this;
		harmony = new Harmony("LuaCsForBarotrauma");
		patchModuleBuilder = new Lazy<ModuleBuilder>(CreateModuleBuilder);
		UserData.RegisterType<ParameterTable>();
	}

	private static void ValidatePatchTarget(MethodBase method)
	{
		if (prohibitedHooks.Any((string h) => method.DeclaringType.FullName.StartsWith(h)))
		{
			throw new ArgumentException("Hooks into the modding environment are prohibited.");
		}
	}

	private static string NormalizeIdentifier(string identifier)
	{
		return identifier?.Trim().ToLowerInvariant();
	}

	private ModuleBuilder CreateModuleBuilder()
	{
		string assemblyName = $"LuaCsHookPatch-{Guid.NewGuid():N}";
		AssemblyBuilder assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(assemblyName), AssemblyBuilderAccess.RunAndCollect);
		ModuleBuilder moduleBuilder = assemblyBuilder.DefineDynamicModule("LuaCsHookPatch");
		TypeBuilder typeBuilder = moduleBuilder.DefineType("System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute", TypeAttributes.Sealed, typeof(Attribute));
		CustomAttributeBuilder customAttribute = new CustomAttributeBuilder(typeof(AttributeUsageAttribute).GetConstructor(new Type[1] { typeof(AttributeTargets) }), new object[1] { AttributeTargets.Assembly }, new PropertyInfo[1] { typeof(AttributeUsageAttribute).GetProperty("AllowMultiple") }, new object[1] { true });
		typeBuilder.SetCustomAttribute(customAttribute);
		FieldBuilder field = typeBuilder.DefineField("assemblyName", typeof(string), FieldAttributes.Private | FieldAttributes.InitOnly);
		Emit emit = Emit.BuildConstructor(new Type[1] { typeof(string) }, typeBuilder, MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, CallingConventions.Standard | CallingConventions.HasThis);
		emit.LoadArgument(0);
		emit.LoadArgument(1);
		emit.StoreField(field);
		emit.Return();
		emit.CreateConstructor();
		Emit emit2 = Emit.BuildMethod(typeof(string), new Type[0], typeBuilder, "get_AttributeName", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, CallingConventions.Standard | CallingConventions.HasThis);
		emit2.LoadArgument(0);
		emit2.LoadField(field);
		emit2.Return();
		PropertyBuilder propertyBuilder = typeBuilder.DefineProperty("AttributeName", PropertyAttributes.None, typeof(string), null);
		propertyBuilder.SetGetMethod(emit2.CreateMethod());
		Type type = typeBuilder.CreateTypeInfo().AsType();
		string[] array = new string[2] { "Barotrauma", "DedicatedServer" };
		string[] array2 = array;
		foreach (string text in array2)
		{
			ConstructorInfo? constructor = type.GetConstructor(new Type[1] { typeof(string) });
			object[] constructorArgs = new string[1] { text };
			CustomAttributeBuilder customAttribute2 = new CustomAttributeBuilder(constructor, constructorArgs);
			assemblyBuilder.SetCustomAttribute(customAttribute2);
		}
		return moduleBuilder;
	}

	private static MethodBase ResolveMethod(string className, string methodName, string[] parameters)
	{
		Type classType = LuaCsSetup.Instance.PluginManagementService.GetType(className);
		if (classType == null)
		{
			throw new ScriptRuntimeException("invalid class name '" + className + "'");
		}
		MethodBase methodBase = null;
		try
		{
			if (parameters != null)
			{
				Type[] parameterTypes = new Type[parameters.Length];
				for (int i = 0; i < parameters.Length; i++)
				{
					Type type = LuaCsSetup.Instance.PluginManagementService.GetType(parameters[i]);
					if (type == null)
					{
						throw new ScriptRuntimeException("invalid parameter type '" + parameters[i] + "'");
					}
					parameterTypes[i] = type;
				}
				MethodBase methodBase2 = ((methodName == ".cctor") ? classType.TypeInitializer : ((!(methodName == ".ctor")) ? ((MethodBase)classType.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, parameterTypes, null)) : ((MethodBase)(from x in classType.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Except(new ConstructorInfo[1] { classType.TypeInitializer })
					where (from parameterInfo in x.GetParameters()
						select parameterInfo.ParameterType).SequenceEqual(parameterTypes)
					select x).SingleOrDefault())));
				methodBase = methodBase2;
			}
			else
			{
				if (methodName == ".cctor")
				{
					throw new ScriptRuntimeException("type initializers can't have parameters");
				}
				MethodBase methodBase2 = ((!(methodName == ".ctor")) ? ((MethodBase)classType.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)) : ((MethodBase)GetCtor()));
				methodBase = methodBase2;
			}
		}
		catch (AmbiguousMatchException)
		{
			throw new ScriptRuntimeException("ambiguous method signature");
		}
		if (methodBase == null)
		{
			string value = ((parameters == null) ? "" : string.Join(", ", parameters));
			throw new ScriptRuntimeException($"method '{methodName}({value})' not found in class '{className}'");
		}
		return methodBase;
		ConstructorInfo GetCtor()
		{
			IEnumerator<ConstructorInfo> enumerator = classType.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Except(new ConstructorInfo[1] { classType.TypeInitializer }).GetEnumerator();
			if (!enumerator.MoveNext())
			{
				return null;
			}
			ConstructorInfo current = enumerator.Current;
			if (enumerator.MoveNext())
			{
				throw new AmbiguousMatchException();
			}
			return current;
		}
	}

	private MethodInfo CreateDynamicHarmonyPatch(string identifier, MethodBase original, ILuaCsHook.HookMethodType hookType)
	{
		List<DynamicParameterMapping> parameters = new List<DynamicParameterMapping>
		{
			new DynamicParameterMapping("__originalMethod", null, typeof(MethodBase)),
			new DynamicParameterMapping("__instance", null, typeof(object))
		};
		bool hasReturnType = original is MethodInfo methodInfo && methodInfo.ReturnType != typeof(void);
		if (hasReturnType)
		{
			parameters.Add(new DynamicParameterMapping("__result", null, typeof(object).MakeByRefType()));
		}
		ParameterInfo[] parameters2 = original.GetParameters();
		foreach (ParameterInfo parameterInfo in parameters2)
		{
			string name = parameterInfo.Name;
			Type parameterType = parameterInfo.ParameterType;
			Type harmonyPatchParamType = (parameterType.IsByRef ? parameterType : parameterType.MakeByRefType());
			parameters.Add(new DynamicParameterMapping(name, parameterType, harmonyPatchParamType));
		}
		ModuleBuilder value = patchModuleBuilder.Value;
		string value2 = ((original.DeclaringType != null) ? (MangleName(original.DeclaringType) + "-" + MangleName(original)) : MangleName(original));
		TypeBuilder typeBuilder = value.DefineType($"Patch_{identifier}_{Guid.NewGuid():N}_{value2}", TypeAttributes.Public);
		FieldBuilder field = typeBuilder.DefineField("LuaCs", typeof(LuaCsSetup), FieldAttributes.Public | FieldAttributes.Static);
		string name2 = ((hookType == ILuaCsHook.HookMethodType.Before) ? "HarmonyPrefix" : "HarmonyPostfix");
		Emit emit = Emit.BuildMethod((hookType == ILuaCsHook.HookMethodType.Before) ? typeof(bool) : typeof(void), parameters.Select((DynamicParameterMapping x) => x.HarmonyPatchParamType).ToArray(), typeBuilder, name2, MethodAttributes.Public | MethodAttributes.Static, CallingConventions.Standard);
		Sigil.Label labelReturn = emit.DefineLabel("endOfFunction");
		emit.BeginExceptionBlock(out var forTry);
		Local harmonyReturnValue = emit.DeclareLocal<bool>("harmonyReturnValue");
		emit.LoadConstant(b: true);
		emit.StoreLocal(harmonyReturnValue);
		Local local = emit.DeclareLocal<MethodKey>("patchKey");
		emit.LoadArgument(0);
		emit.CastClass<MethodBase>();
		emit.Call(typeof(MethodKey).GetMethod("Create"));
		emit.StoreLocal(local);
		Local local2 = emit.DeclareLocal<bool>("patchExists");
		Local local3 = emit.DeclareLocal<PatchedMethod>("patches");
		emit.LoadField(typeof(LuaPatcherService).GetField("instance", BindingFlags.Static | BindingFlags.NonPublic));
		emit.LoadField(typeof(LuaPatcherService).GetField("registeredPatches", BindingFlags.Instance | BindingFlags.NonPublic));
		emit.LoadLocal(local);
		emit.LoadLocalAddress(local3);
		emit.Call(typeof(Dictionary<MethodKey, PatchedMethod>).GetMethod("TryGetValue"));
		emit.StoreLocal(local2);
		emit.LoadLocal(local2);
		emit.IfNot(delegate(Emit il)
		{
			il.Leave(labelReturn);
		});
		Local local4 = emit.DeclareLocal<Dictionary<string, object>>("parameterDict");
		emit.LoadConstant(parameters.Count((DynamicParameterMapping x) => x.OriginalMethodParamType != null));
		emit.NewObject(typeof(Dictionary<string, object>), typeof(int));
		emit.StoreLocal(local4);
		for (ushort num = 0; num < parameters.Count; num++)
		{
			if (!(parameters[num].OriginalMethodParamType == null))
			{
				emit.LoadLocal(local4);
				emit.LoadConstant(parameters[num].ParameterName);
				emit.LoadArgument(num);
				emit.ToObject(parameters[num].HarmonyPatchParamType);
				emit.Call(typeof(Dictionary<string, object>).GetMethod("Add"));
			}
		}
		Local ptable = emit.DeclareLocal<ParameterTable>("ptable");
		emit.LoadLocal(local4);
		emit.NewObject(typeof(ParameterTable), typeof(Dictionary<string, object>));
		emit.StoreLocal(ptable);
		if (hasReturnType && hookType == ILuaCsHook.HookMethodType.After)
		{
			emit.LoadLocal(ptable);
			emit.LoadArgument(2);
			emit.ToObject(parameters[2].HarmonyPatchParamType);
			emit.Call(typeof(ParameterTable).GetProperty("OriginalReturnValue").GetSetMethod(nonPublic: true));
		}
		Local local5 = emit.DeclareLocal<IEnumerator<LuaCsPatch>>("enumerator");
		emit.LoadLocal(local3);
		emit.CallVirtual(typeof(PatchedMethod).GetMethod((hookType == ILuaCsHook.HookMethodType.Before) ? "GetPrefixEnumerator" : "GetPostfixEnumerator", BindingFlags.Instance | BindingFlags.Public));
		emit.StoreLocal(local5);
		Sigil.Label label = emit.DefineLabel("updateParameters");
		emit.ForEachEnumerator<LuaCsPatch>(local5, delegate(Emit il, Local current, Sigil.Label labelLeave)
		{
			Local luaReturnValue = il.DeclareLocal<DynValue>("luaReturnValue");
			il.LoadLocal(current);
			il.Call(typeof(LuaCsPatch).GetProperty("PatchFunc").GetGetMethod());
			il.LoadArgument(1);
			il.LoadLocal(ptable);
			il.CallVirtual(typeof(LuaCsPatchFunc).GetMethod("Invoke"));
			il.StoreLocal(luaReturnValue);
			if (hasReturnType)
			{
				Local ptableReturnValue = il.DeclareLocal<object>("ptableReturnValue");
				il.LoadLocal(ptable);
				il.Call(typeof(ParameterTable).GetProperty("ReturnValue").GetGetMethod());
				il.StoreLocal(ptableReturnValue);
				il.LoadLocal(ptableReturnValue);
				il.If(delegate(Emit emit2)
				{
					emit2.LoadArgument(2);
					emit2.LoadLocal(ptableReturnValue);
					emit2.StoreIndirect(typeof(object));
					emit2.Break();
				});
				il.LoadLocal(luaReturnValue);
				il.If(delegate(Emit emit2)
				{
					emit2.LoadLocal(luaReturnValue);
					emit2.Call(typeof(DynValue).GetMethod("IsVoid"));
					emit2.IfNot(delegate(Emit emit3)
					{
						Local local7 = emit3.DeclareLocal<Type>("csReturnType");
						emit3.LoadType(((MethodInfo)original).ReturnType);
						emit3.StoreLocal(local7);
						Local local8 = emit3.DeclareLocal<object>("csReturnValue");
						emit3.LoadLocal(luaReturnValue);
						emit3.LoadLocal(local7);
						emit3.Call(typeof(DynValue).GetMethod("ToObject", BindingFlags.Instance | BindingFlags.Public, null, new Type[1] { typeof(Type) }, null));
						emit3.StoreLocal(local8);
						emit3.LoadArgument(2);
						emit3.LoadLocal(local8);
						emit3.StoreIndirect(typeof(object));
					});
				});
			}
			il.LoadLocal(ptable);
			il.Call(typeof(ParameterTable).GetProperty("PreventExecution").GetGetMethod());
			il.If(delegate(Emit emit2)
			{
				emit2.LoadConstant(b: false);
				emit2.StoreLocal(harmonyReturnValue);
				emit2.Leave(labelLeave);
			});
		});
		Local local6 = emit.DeclareLocal<Dictionary<string, object>>("modifiedParameters");
		emit.LoadLocal(ptable);
		emit.Call(typeof(ParameterTable).GetProperty("ModifiedParameters").GetGetMethod());
		emit.StoreLocal(local6);
		Local modifiedValue = emit.DeclareLocal<object>("modifiedValue");
		ushort i2;
		for (i2 = 0; i2 < parameters.Count; i2++)
		{
			if (parameters[i2].OriginalMethodParamType == null)
			{
				continue;
			}
			emit.LoadLocal(local6);
			emit.LoadConstant(parameters[i2].ParameterName);
			emit.LoadLocalAddress(modifiedValue);
			emit.Call(typeof(Dictionary<string, object>).GetMethod("TryGetValue"));
			emit.If(delegate(Emit il)
			{
				Type elementType = parameters[i2].HarmonyPatchParamType.GetElementType();
				il.LoadArgument(i2);
				il.LoadLocalAndCast(modifiedValue, elementType);
				if (elementType.IsValueType)
				{
					il.StoreObject(elementType);
				}
				else
				{
					il.StoreIndirect(elementType);
				}
			});
		}
		emit.MarkLabel(labelReturn);
		emit.BeginCatchAllBlock(forTry, out var forCatch);
		Local exception = emit.DeclareLocal<Exception>("exception");
		emit.StoreLocal(exception);
		emit.LoadField(field);
		emit.If(delegate(Emit il)
		{
			il.LoadLocal(exception);
			il.LoadConstant(2);
			il.Call(typeof(LuaCsLogger).GetMethod("HandleException", BindingFlags.Static | BindingFlags.Public));
		});
		emit.EndCatchBlock(forCatch);
		emit.EndExceptionBlock(forTry);
		if (hookType == ILuaCsHook.HookMethodType.Before)
		{
			emit.LoadLocal(harmonyReturnValue);
		}
		emit.Return();
		MethodBuilder methodBuilder = emit.CreateMethod();
		for (int num2 = 0; num2 < parameters.Count; num2++)
		{
			methodBuilder.DefineParameter(num2 + 1, ParameterAttributes.None, parameters[num2].ParameterName);
		}
		Type type = typeBuilder.CreateType();
		type.GetField("LuaCs", BindingFlags.Static | BindingFlags.Public).SetValue(null, LuaCsSetup.Instance);
		return type.GetMethod(name2, BindingFlags.Static | BindingFlags.Public);
		static string MangleName(object o)
		{
			return InvalidIdentifierCharsRegex.Replace(o?.ToString(), "_");
		}
	}

	private string Patch(string identifier, MethodBase method, LuaCsPatchFunc patch, ILuaCsHook.HookMethodType hookType = ILuaCsHook.HookMethodType.Before)
	{
		if (method == null)
		{
			throw new ArgumentNullException("method");
		}
		if (patch == null)
		{
			throw new ArgumentNullException("patch");
		}
		ValidatePatchTarget(method);
		if (identifier == null)
		{
			identifier = Guid.NewGuid().ToString("N");
		}
		identifier = NormalizeIdentifier(identifier);
		MethodKey key = MethodKey.Create(method);
		if (!registeredPatches.TryGetValue(key, out var value))
		{
			MethodInfo methodInfo = CreateDynamicHarmonyPatch(identifier, method, ILuaCsHook.HookMethodType.Before);
			MethodInfo methodInfo2 = CreateDynamicHarmonyPatch(identifier, method, ILuaCsHook.HookMethodType.After);
			harmony.Patch(method, new HarmonyMethod(methodInfo), new HarmonyMethod(methodInfo2));
			PatchedMethod patchedMethod = (registeredPatches[key] = new PatchedMethod(methodInfo, methodInfo2));
			value = patchedMethod;
		}
		switch (hookType)
		{
		case ILuaCsHook.HookMethodType.Before:
			if (value.Prefixes.Remove(identifier))
			{
				LuaCsLogger.LogMessage("Replacing existing prefix: " + identifier);
			}
			value.Prefixes.Add(identifier, new LuaCsPatch
			{
				Identifier = identifier,
				PatchFunc = patch
			});
			break;
		case ILuaCsHook.HookMethodType.After:
			if (value.Postfixes.Remove(identifier))
			{
				LuaCsLogger.LogMessage("Replacing existing postfix: " + identifier);
			}
			value.Postfixes.Add(identifier, new LuaCsPatch
			{
				Identifier = identifier,
				PatchFunc = patch
			});
			break;
		}
		return identifier;
	}

	public string Patch(string identifier, string className, string methodName, string[] parameterTypes, LuaCsPatchFunc patch, ILuaCsHook.HookMethodType hookType = ILuaCsHook.HookMethodType.Before)
	{
		MethodBase method = ResolveMethod(className, methodName, parameterTypes);
		return Patch(identifier, method, patch, hookType);
	}

	public string Patch(string identifier, string className, string methodName, LuaCsPatchFunc patch, ILuaCsHook.HookMethodType hookType = ILuaCsHook.HookMethodType.Before)
	{
		MethodBase method = ResolveMethod(className, methodName, null);
		return Patch(identifier, method, patch, hookType);
	}

	public string Patch(string className, string methodName, string[] parameterTypes, LuaCsPatchFunc patch, ILuaCsHook.HookMethodType hookType = ILuaCsHook.HookMethodType.Before)
	{
		MethodBase method = ResolveMethod(className, methodName, parameterTypes);
		return Patch(null, method, patch, hookType);
	}

	public string Patch(string className, string methodName, LuaCsPatchFunc patch, ILuaCsHook.HookMethodType hookType = ILuaCsHook.HookMethodType.Before)
	{
		MethodBase method = ResolveMethod(className, methodName, null);
		return Patch(null, method, patch, hookType);
	}

	private bool RemovePatch(string identifier, MethodBase method, ILuaCsHook.HookMethodType hookType)
	{
		if (identifier == null)
		{
			throw new ArgumentNullException("identifier");
		}
		identifier = NormalizeIdentifier(identifier);
		MethodKey key = MethodKey.Create(method);
		if (!registeredPatches.TryGetValue(key, out var value))
		{
			return false;
		}
		return hookType switch
		{
			ILuaCsHook.HookMethodType.Before => value.Prefixes.Remove(identifier), 
			ILuaCsHook.HookMethodType.After => value.Postfixes.Remove(identifier), 
			_ => throw new ArgumentException("Invalid HookMethodType enum value.", "hookType"), 
		};
	}

	public bool RemovePatch(string identifier, string className, string methodName, string[] parameterTypes, ILuaCsHook.HookMethodType hookType)
	{
		MethodBase method = ResolveMethod(className, methodName, parameterTypes);
		return RemovePatch(identifier, method, hookType);
	}

	public bool RemovePatch(string identifier, string className, string methodName, ILuaCsHook.HookMethodType hookType)
	{
		MethodBase method = ResolveMethod(className, methodName, null);
		return RemovePatch(identifier, method, hookType);
	}

	private void ClearAll()
	{
		harmony?.UnpatchSelf();
		foreach (var (_, patchedMethod2) in registeredPatches)
		{
			patchedMethod2.HarmonyPrefixMethod.DeclaringType.GetField("LuaCs", BindingFlags.Static | BindingFlags.Public).SetValue(null, null);
			patchedMethod2.HarmonyPostfixMethod.DeclaringType.GetField("LuaCs", BindingFlags.Static | BindingFlags.Public).SetValue(null, null);
		}
		registeredPatches.Clear();
		compatHookPrefixMethods.Clear();
		compatHookPostfixMethods.Clear();
	}

	public void Dispose()
	{
		IsDisposed = true;
		ClearAll();
	}

	public FluentResults.Result Reset()
	{
		ClearAll();
		return FluentResults.Result.Ok();
	}
}
You are not using the latest version of the tool, please update.
Latest version is '11.1.0.9782' (yours is '9.1.0.7988')
