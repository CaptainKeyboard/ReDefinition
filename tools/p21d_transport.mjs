// NCEP R1 potential condensate transport for p21d_transport.py.
// Units: metres above ground, kelvin, hPa, J/kg, kg/kg and kg/(m² s).
import {readFile, writeFile} from 'node:fs/promises'
import {join} from 'node:path'
import assert from 'node:assert/strict'
import {endianness} from 'node:os'

const [, ,root,mode,...years]=process.argv
assert.equal(endianness(),'LE','Expected little-endian float64 input')
const g=9.81, cp=1004, lv=2.5e6
const levels=[1000,925,850,700,600,500,400,300,250,200]
const zi=[[1620,1730,1730,1580,1360,1250,1080,700,700],[1770,2400,2200,1740,1500,1320,680,380,380]]
const clip=x=>Math.max(0,Math.min(1,x))
function depth(i,land){
  const x=Math.abs(90-2.5*Math.floor(i/144))/10-.5,k=Math.floor(x),t=x-k
  const at=j=>zi[land][j<0?-1-j:j>8?17-j:j]
  return .5*((-(t**3)+2*t*t-t)*at(k-1)+(3*t**3-5*t*t+2)*at(k)+
             (-3*t**3+4*t*t+t)*at(k+1)+(t**3-t*t)*at(k+2))
}
function sat(t,p){
  const es=6.112*Math.exp(17.67*(t-273.15)/(t-29.65))
  return .622*es/(p-.378*es)
}
function reference(t,p){
  const c=t-273.15,a=clip((t-250.16)/23)**2
  const e=6.112*(a*Math.exp(17.67*c/(c+243.5))+(1-a)*Math.exp(22.46*c/(c+272.62)))
  return .622*e/(p-.378*e)
}

// The three humidity arrival levels can change order over mountains.
// Boundary pressures follow the unsorted layers. Temperature and RH are
// linear in height and pressure is interpolated logarithmically.
const zs=new Float64Array(11), ps=new Float64Array(11)
const ts=new Float64Array(11), rs=new Float64Array(11)
const bounds=new Float64Array(4), heights=new Float64Array(4)
const capacity=new Float64Array(4), pressureAt=new Float64Array(4)
function column(x,r){
  const site=x[0],ground=x[1],land=x[2],terrain=Math.max(0,ground)
  const t0=x[3],p0=x[4]/100,rh=clip(x[5]/100),q0=rh*sat(t0,p0)
  ps[0]=p0
  ts[0]=t0
  rs[0]=rh
  let n=1,lcl=rh===1?0:5000
  for(let k=0;k<10;k++){
    const p=levels[k],z=x[6+k]-ground
    if(p>=p0||z<=0)continue
    const prev=n-1
    if(z<=zs[prev])throw Error('Nonmonotone level')
    zs[n]=z
    ps[n]=p
    ts[n]=x[16+k]
    rs[n]=k<8?clip(x[26+k]/100):0
    if(lcl===5000&&q0>=sat(t0-g*z/cp,p)){
      const scale=Math.log(p/ps[prev])/(z-zs[prev])
      let left=zs[prev],right=z
      for(let iter=0;iter<18;iter++){
        const mid=(left+right)/2
        if(q0>=sat(t0-g*mid/cp,ps[prev]*Math.exp(scale*(mid-zs[prev]))))right=mid
        else left=mid
      }
      lcl=Math.min(5000,(left+right)/2)
    }
    n++
  }
  r[0]=site
  r[1]=t0
  r[2]=q0
  r[3]=lcl
  r[4]=land
  if(lcl>=5000)return
  r[5]=rh
  heights[1]=depth(site,land)/2
  heights[2]=Math.max(1000,5000-terrain)
  heights[3]=Math.max(1000,9000-terrain)
  bounds[1]=(heights[1]+heights[2])/2
  bounds[2]=(heights[2]+heights[3])/2
  bounds[3]=11000-terrain
  const crossed=heights[1]>=heights[2]
  heights.sort()
  pressureAt[0]=p0
  for(let j=1;j<=3;j++){
    let k=1
    while(k<n-1&&zs[k]<bounds[j])k++
    let f=(bounds[j]-zs[k-1])/(zs[k]-zs[k-1])
    pressureAt[j]=ps[k-1]*Math.exp(f*Math.log(ps[k]/ps[k-1]))
    if(j===1)r[9]=(1-f)*rs[k-1]+f*rs[k]
    k=1
    while(k<n&&zs[k]<heights[j])k++
    if(k===n)throw Error('Unbracketed arrival')
    f=(heights[j]-zs[k-1])/(zs[k]-zs[k-1])
    const t=ts[k-1]+f*(ts[k]-ts[k-1]),p=ps[k-1]*Math.exp(f*Math.log(ps[k]/ps[k-1]))
    r[5+j]=(1-f)*rs[k-1]+f*rs[k]
    r[9+j]=heights[j]
    capacity[j]=reference(t,p)
  }
  let wet=0,total=0
  for(let j=1;j<=3;j++){
    const k=crossed&&j<=2?3-j:j
    const w=capacity[k]*Math.max(0,pressureAt[j-1]-pressureAt[j])
    total+=w
    wet+=w*r[5+k]
  }
  if(!(total>0&&wet>=0&&wet<=total))throw Error('Column moisture')
  r[14]=wet/total
  const dz=(5000-lcl)/8
  let k=1
  for(let j=0;j<=8;j++){
    const z=j===8?5000:lcl+j*dz
    while(k<n&&zs[k]<z)k++
    if(k===n)throw Error('Unbracketed ascent')
    const left=Math.max(lcl,zs[k-1]),right=Math.min(5000,zs[k])
    const depth=zs[k]-zs[k-1]
    if(!(right>left))throw Error('Empty ascent')
    const f=(left-zs[k-1])/depth+(right-left)/depth*(z-left)/(right-left)
    r[18+2*j]=ts[k-1]+f*(ts[k]-ts[k-1])
    r[19+2*j]=ps[k-1]*Math.exp(f*Math.log(ps[k]/ps[k-1]))
  }
}

// Entraining plume with 150 m initial radius, ten degree half angle
// and 0.2/r dilution. Eight intervals from condensation to 5 km.
const slope=Math.tan(Math.PI/18),power=.2/slope,a=150/slope
const change=new Float64Array(9),dryB=new Float64Array(9),moistB=new Float64Array(9)
const gradient=new Float64Array(9),limit=new Float64Array(9)
let dryTop,temp,pressure,qTop,factor
function prepare(r){
 const lo=r[10],hi=r[11],top=r[12],mid=.5*(lo+hi),dz=(5000-r[3])/8
 let h=cp*r[1]+lv*r[2],q=r[2],s=0,oldH,oldQ,oldS
 factor=r[14]*Math.sqrt(dz)
 for(let j=0;j<=8;j++){
  const z=j===8?5000:r[3]+j*dz,t=r[18+2*j],p=r[19+2*j]
  const qs=sat(t,p)
  let base,weight=0
  if(z>lo&&z<hi){
   weight=z<=mid?(z-lo)/(mid-lo):(hi-z)/(hi-mid)
   base=(1-weight)*(z<=mid?r[6]:r[7])
  }else if(z<=lo)base=r[5]+z/lo*(r[6]-r[5])
  else base=r[7]+Math.min(1,(z-hi)/(top-hi))*(r[8]-r[7])
  let envSat=qs
  if(t<273.16){
   const c=t-273.15,frac=Math.max(0,(t-250.16)/23)**2
   const e=6.112*(frac*Math.exp(17.67*c/(c+243.5))+(1-frac)*Math.exp(22.46*c/(c+272.62)))
   envSat=.622*e/(p-.378*e)
  }
  const envQ=base*envSat,envH=cp*t+g*z+lv*envQ,envS=weight*envSat
  if(!j)dryB[0]=g*((r[1]-g*z/cp)/t-1)
  else{
   const d=dz/(z+a),w=-Math.expm1(power*Math.log1p(-d))
   const e=d<1e-6?power*d/2:(power-(1-d)*w/d)/(1+power)
   h+=w*(oldH-h)+e*(envH-oldH)
   q+=w*(oldQ-q)+e*(envQ-oldQ)
   s+=w*(oldS-s)+e*(envS-oldS)
   const td=(h-lv*q-g*z)/cp
   const k=g/(t*(cp+lv*lv*qs*.622/(287*t*t)))
   change[j]=s
   limit[j]=sat(td,p)-q
   dryB[j]=g*(td/t-1)
   moistB[j]=k*(h-cp*t-g*z-lv*qs)
   gradient[j]=k*lv*s
   if(j===8){
    dryTop=td
    temp=t
    pressure=p
    qTop=q
    assert(s>=0)
   }
  }
  oldH=envH
  oldQ=envQ
  oldS=envS
 }
}
function flux(c){
 const b=moistB[8]+gradient[8]*c
 if(change[8]*c<limit[8]||b<=0)return 0
 let sum=dryB[0]+b
 for(let j=1;j<8;j++)
  sum+=2*(change[j]*c<limit[j]?dryB[j]:moistB[j]+gradient[j]*c)
 if(sum<=0)return 0
 const q=qTop+change[8]*c
 let lo=Math.max(temp,dryTop),hi=dryTop+lv*q/cp
 for(let j=0;j<38;j++){
  const t=.5*(lo+hi)
  if(cp*(t-dryTop)<lv*(q-sat(t,pressure)))lo=t
  else hi=t
 }
 const t=.5*(lo+hi)
 return factor*Math.sqrt(sum)*Math.max(0,q-sat(t,pressure))*100*pressure/(287*t)
}

// For fixed temperatures and pressures both total water and moist static
// energy are affine in the conditional midpoint RH. Only evaluate the
// supported part of its distribution. The test year never contributes.
async function read(name) {
  const b=await readFile(join(root,name+'.bin'))
  assert(b.byteLength>0&&b.byteLength%8===0,'Incomplete '+name)
  return new Float64Array(b.buffer,b.byteOffset,b.byteLength/8)
}
async function save(name,x) {
  await writeFile(join(root,name+'.bin'),Buffer.from(x.buffer),{flag:'wx'})
}
async function prepareYear(year) {
  const source=await read('columns_'+year)
  assert.equal(source.length%34,0)
  const rows=new Float64Array(source.length/34*36)
  for(let i=0;i<source.length/34;i++)
    column(source.subarray(34*i,34*i+34),rows.subarray(36*i,36*i+36))
  await save('profiles_'+year,rows)
}
async function integrate(year,prob) {
  const rows=await read('profiles_'+year)
  assert.equal(rows.length%36,0,'Incomplete profile row')
  const result=new Float64Array(rows.length/36*10)
  for(let i=0;i<rows.length/36;i++){
    const r=rows.subarray(36*i,36*i+36)
    if(r[3]>=5000)continue
    prepare(r)
    if(change[8]<limit[8]||moistB[8]+gradient[8]<=0)continue
    const key=(10*Math.min(9,Math.floor(r[6]*10))+Math.min(9,Math.floor(r[7]*10)))*60+
      12*Math.min(4,Math.floor(r[5]*5))+Math.max(0,Math.min(11,Math.floor((r[1]-r[34])/5)))
    const start=1010*(key*2+r[4])
    for(let j=0;j<=100;j++){
      const v=flux(j/100)
      if(!v)continue
      for(let k=0;k<10;k++)
        if(k!==year-2013)result[10*i+k]+=v*prob[start+10*j+k]
    }
  }
  await save('flux_'+year,result)
}
assert(['profiles','flux'].includes(mode))
const prob=mode==='flux'?await read('midpoint'):null
if(prob)assert.equal(prob.length,12000*101*10)
for(const year of years.map(Number)){
  assert(Number.isInteger(year)&&year>=2013&&year<=2022)
  if(prob)await integrate(year,prob)
  else await prepareYear(year)
  console.log(mode,year)
}
