"""Generate typed JNI entrances and the fixed worker interface for one pinned Krunch ABI."""
import re, sys
from pathlib import Path

destination = Path(sys.argv[1])
types = {'void':('V','void','Void'), 'int':('I','jint','Int'), 'long':('J','jlong','Long'), 'double':('D','jdouble','Double'), 'boolean':('Z','jboolean','Boolean'), 'int[]':('[I','jintArray','Object'), 'double[]':('[D','jdoubleArray','Object'), 'byte[]':('[B','jbyteArray','Object'), 'String':('Ljava/lang/String;','jstring','Object'), 'ByteBuffer':('Ljava/nio/ByteBuffer;','jobject','Object'), 'Vector3dc':('Lorg/joml/Vector3dc;','jobject','Object')}
jwrap={'void':'','int':'(Integer)','long':'(Long)','double':'(Double)','boolean':'(Boolean)','byte[]':'(byte[])'}
cdecl=['#include <jni.h>','#include <stddef.h>','#include "channel.inc"']
methods=[]; jfiles={}; stubs=[]; wrappers=[]
known_types = {value[0]: key for key, value in types.items()}
token = re.compile("|".join(re.escape(t) for t in sorted(known_types, key=len, reverse=True)))
for line in Path(__file__).with_name("abi.tsv").read_text().splitlines():
  cls, m, sig, buffer_index = line.split("\t")
  args, result = sig[1:].split(")")
  codes = token.findall(args)
  if "".join(codes) != args:
    raise ValueError(sig)
  ty = [known_types[c] for c in codes]
  ret = known_types[result]
  export = 'Java_'+cls.replace('_','_1').replace('.','_')+'_'+m
  idx = len(methods)
  vs = ['a'+str(i) for i in range(len(ty))]
  cs=', '.join(types[x][1]+' '+v for x,v in zip(ty,vs))
  tail=(', '+cs) if cs else ''
  jargs=', '.join(x+' '+v for x,v in zip(ty,vs))
  use=(', '+', '.join(vs)) if vs else ''
  out=types[ret][1]; kind=types[ret][2]
  cdecl.append('JNIEXPORT '+out+' JNICALL '+export+'(JNIEnv *e, jclass owner'+tail+') {')
  if m=='getDirectBufferAddress':
   cdecl+=['    jlong address=(jlong)(intptr_t)(*e)->GetDirectBufferAddress(e,a0);','    (*e)->CallStaticVoidMethod(e,bridge,remember,address,a0);','    return address;']
  else:
   if ret=='Vector3dc':
    cdecl+=['    jdoubleArray coords=(jdoubleArray)(*e)->CallStaticObjectMethod(e,channel,entries['+str(idx)+']'+use+');','    if ((*e)->ExceptionCheck(e) || !coords) return NULL;','    jdouble xyz[3]; (*e)->GetDoubleArrayRegion(e,coords,0,3,xyz);','    jclass vec=(*e)->FindClass(e,"org/joml/Vector3d");','    if (!vec || (*e)->ExceptionCheck(e)) return NULL;','    jmethodID ctor=(*e)->GetMethodID(e,vec,"<init>","(DDD)V");','    return ctor ? (*e)->NewObject(e,vec,ctor,xyz[0],xyz[1],xyz[2]) : NULL;']
   else:
    cdecl.append('    '+('return ('+out+')' if out!='void' else '')+'(*e)->CallStatic'+kind+'Method(e,channel,entries['+str(idx)+']'+use+');')
  cdecl.append('}')
  methods.append((cls, m, sig, int(buffer_index)))
  jfiles.setdefault(cls,[]).append('  public static native '+ret+' '+m+'('+jargs+');')
  if m=='getDirectBufferAddress': continue
  r='double[]' if ret=='Vector3dc' else ret
  expr='Bridge.call('+str(idx)+',new Object[]{'+','.join(vs)+'})'
  wrappers.append('  public static '+r+' m'+str(idx)+'('+jargs+'){ '+('return '+jwrap.get(r,'('+r+')') if ret!='void' else '')+expr+'; }')
destination.mkdir(parents=True,exist_ok=True)
def save(rel,txt):
 p=destination/rel;p.parent.mkdir(parents=True,exist_ok=True);p.write_text(txt)
for cls,lines in jfiles.items():
 package,bare=cls.rsplit('.',1)
 save('worker/'+cls.replace('.','/')+'.java','package '+package+';\nimport java.nio.ByteBuffer;\nimport org.joml.Vector3dc;\npublic class '+bare+' {\n'+'\n'.join(lines)+'\n}\n')
pkg='nz.work.minecraft.jay.krunch'
save('client/Calls.java','package '+pkg+';\npublic class Calls {\n'+'\n'.join(wrappers)+'\n}\n')
save('shared/abi.tsv',''.join(f'{cls}\t{m}\t{sig}\t{buf}\n' for cls,m,sig,buf in methods))
save('channel.c','\n'.join(cdecl)+'\n')
save('entries.inc','\n'.join('entries[%d]=(*e)->GetStaticMethodID(e,channel,"m%d","%s"); if (!entries[%d]) return JNI_ERR;'%(i,i,sig.replace(')Lorg/joml/Vector3dc;',')[D'),i) for i,(_,m,sig,_) in enumerate(methods) if m!='getDirectBufferAddress'))
