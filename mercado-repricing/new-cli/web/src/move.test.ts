import {describe,it,expect} from 'vitest';
import {prepareMoveTasks,type MoveImage,type MoveStore} from './move';
const stores:MoveStore[]=[{id:'Meli1',name:'Meli 店铺1',number:'1'},{id:'Meli2',name:'Meli 店铺2',number:'2'}];
const image=(name:string,patch:Partial<MoveImage>={}):MoveImage=>({name,size:1024,width:1000,height:1000,index:0,...patch});
describe('local UpSeller move preparation',()=>{
 it('prefers store-specific images over a shared image and keeps exact SKU',()=>{
  const result=prepareMoveTasks([image('nw260305ny.jpg'),image('NW260305NY1.png',{index:1})],stores);
  expect(result.map(t=>[t.sku,t.store.id,t.image?.index,t.issues])).toEqual([['NW260305NY','Meli1',1,[]],['NW260305NY','Meli2',0,[]]]);
 });
 it('ignores dedicated images for configured stores outside the selected destinations',()=>{
  expect(prepareMoveTasks([image('NW260305NY2.png')],[stores[0]],stores)).toEqual([]);
 });
 it('reports missing images for each selected destination',()=>{
  const result=prepareMoveTasks([image('NW260305NY1.png')],stores);
  expect(result[1].image).toBeUndefined();expect(result[1].issues.join()).toContain('缺少');
 });
 it('blocks duplicate SKU images even if extensions or case differ',()=>{
  expect(prepareMoveTasks([image('SKU_A.jpg'),image('sku_a.png')],stores)[0].issues.join()).toContain('重复');
 });
 it('does not guess a numeric suffix for arbitrary SKUs',()=>{
  expect(prepareMoveTasks([image('AB123.png')],stores)[0].sku).toBe('AB123');
 });
 it('rejects small, unreadable or empty images and invalid names',()=>{
  for(const file of [image('SKU.jpg',{width:799}),image('SKU.jpg',{height:0}),image('SKU.jpg',{size:0}),image('商品 SKU.png')]){
   expect(prepareMoveTasks([file],stores)[0].issues.length).toBeGreaterThan(0);
  }
 });
 it('does not silently drop a filename with an unknown store suffix',()=>{
  expect(prepareMoveTasks([image('NW260305NY9.png')],stores)[0].issues.join()).toContain('店铺编号');
 });
 it('has stable per-store task identity and rejects empty destinations',()=>{
  const files=[image('SKU_A.jpg')];expect(prepareMoveTasks(files,stores)[0].id).not.toBe(prepareMoveTasks(files,stores)[1].id);
  expect(prepareMoveTasks(files,[])).toEqual([]);
 });
});
