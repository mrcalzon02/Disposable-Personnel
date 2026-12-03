using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

internal sealed class Names : ISignatureTypeProvider<string, object>
{
    internal static string Full(MetadataReader r, TypeDefinitionHandle h)
    {
        var d=r.GetTypeDefinition(h);
        string ns=r.GetString(d.Namespace), n=r.GetString(d.Name);
        return ns.Length==0?n:ns+"."+n;
    }
    internal static string Full(MetadataReader r, TypeReferenceHandle h)
    {
        var d=r.GetTypeReference(h);
        string ns=r.GetString(d.Namespace), n=r.GetString(d.Name);
        return ns.Length==0?n:ns+"."+n;
    }
    internal static string Full(MetadataReader r, EntityHandle h)
    {
        if(h.IsNil)return "";
        if(h.Kind==HandleKind.TypeDefinition)return Full(r,(TypeDefinitionHandle)h);
        if(h.Kind==HandleKind.TypeReference)return Full(r,(TypeReferenceHandle)h);
        if(h.Kind==HandleKind.TypeSpecification)return r.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(new Names(),null);
        return h.Kind.ToString();
    }
    public string GetArrayType(string e,ArrayShape s)=>e+"["+new string(',',Math.Max(0,s.Rank-1))+"]";
    public string GetByReferenceType(string e)=>e+"&";
    public string GetFunctionPointerType(MethodSignature<string> s)=>"fnptr";
    public string GetGenericInstantiation(string g,ImmutableArray<string> a)=>g+"<"+string.Join(",",a)+">";
    public string GetGenericMethodParameter(object c,int i)=>"!!"+i;
    public string GetGenericTypeParameter(object c,int i)=>"!"+i;
    public string GetModifiedType(string m,string t,bool r)=>t;
    public string GetPinnedType(string e)=>e;
    public string GetPointerType(string e)=>e+"*";
    public string GetPrimitiveType(PrimitiveTypeCode c)=>c.ToString();
    public string GetSZArrayType(string e)=>e+"[]";
    public string GetTypeFromDefinition(MetadataReader r,TypeDefinitionHandle h,byte k)=>Full(r,h);
    public string GetTypeFromReference(MetadataReader r,TypeReferenceHandle h,byte k)=>Full(r,h);
    public string GetTypeFromSpecification(MetadataReader r,object c,TypeSpecificationHandle h,byte k)
        =>r.GetTypeSpecification(h).DecodeSignature(this,c);
}

internal static class Program
{
    private static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--mission")
        {
            Environment.ExitCode = MissionProbe.Run(args[1]);
            return;
        }
        if(args.Length!=1)throw new ArgumentException("Assembly-CSharp.dll required");
        using var file=File.OpenRead(args[0]);
        using var pe=new PEReader(file);
        var reader=pe.GetMetadataReader();
        var types=reader.TypeDefinitions.Where(h=>{
            string n=Names.Full(reader,h);
            return n.StartsWith("MGSC.",StringComparison.Ordinal)&&
                (n.EndsWith("GameSettingsScreen",StringComparison.Ordinal)||
                n.IndexOf("OptionsScreen",StringComparison.OrdinalIgnoreCase)>=0||
                n.IndexOf("SettingsView",StringComparison.OrdinalIgnoreCase)>=0||
                n.IndexOf("SettingsScreen",StringComparison.OrdinalIgnoreCase)>=0);
        }).Take(30).ToArray();
        var emitted=new HashSet<TypeDefinitionHandle>();
        foreach(var candidate in types)
        {
            EntityHandle handle=candidate;
            while(handle.Kind==HandleKind.TypeDefinition)
            {
                var current=(TypeDefinitionHandle)handle;
                var type=reader.GetTypeDefinition(current);
                if(!emitted.Add(current))break;
                Console.WriteLine("DP_ABI TYPE "+Names.Full(reader,current)+" BASE "+Names.Full(reader,type.BaseType));
                foreach(var mh in type.GetMethods().Take(250))
                {
                    var m=reader.GetMethodDefinition(mh);
                    var sig=m.DecodeSignature(new Names(),null);
                    var visibility=m.Attributes&MethodAttributes.MemberAccessMask;
                    Console.WriteLine("DP_ABI METHOD "+visibility+" "+((m.Attributes&MethodAttributes.Static)!=0?"static ":"instance ")+
                        sig.ReturnType+" "+reader.GetString(m.Name)+"("+string.Join(",",sig.ParameterTypes)+")");
                }
                foreach(var ph in type.GetProperties().Take(100))
                {
                    var p=reader.GetPropertyDefinition(ph);
                    var sig=p.DecodeSignature(new Names(),null);
                    Console.WriteLine("DP_ABI PROPERTY "+sig.ReturnType+" "+reader.GetString(p.Name));
                }
                handle=type.BaseType;
                if(handle.IsNil)break;
            }
        }
        if(types.Length==0)throw new InvalidDataException("No native settings candidates found.");
    }
}
