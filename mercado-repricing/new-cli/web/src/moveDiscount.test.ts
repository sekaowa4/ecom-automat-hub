import {describe,it,expect} from 'vitest';
import {discountPreview,validDiscountSettings,discountNeedsReview,pricingResultLabel} from './moveDiscount';
describe('move discount',()=>{
 it('keeps source price by default',()=>expect(discountPreview(39.9,{preferential:false,mode:'None',value:0})).toBe(39.9));
 it('subtracts an amount or multiplies percent',()=>{expect(discountPreview(39.9,{preferential:true,mode:'Subtract',value:5})).toBe(34.9);expect(discountPreview(39.9,{preferential:true,mode:'Percent',value:90})).toBe(35.91);});
 it('rejects invalid values',()=>{expect(validDiscountSettings({preferential:true,mode:'Percent',value:101})).toBe(false);expect(validDiscountSettings({preferential:true,mode:'Subtract',value:NaN})).toBe(false);expect(discountPreview(40,{preferential:true,mode:'Subtract',value:41})).toBeNull();});
 it('labels direct price separately from a promotion',()=>expect(pricingResultLabel({status:'Applied',message:'ok',mode:'DirectPrice'})).toBe('原价已设置'));
 it('distinguishes discount review from publication',()=>{expect(discountNeedsReview({status:'NeedsReview',message:'readback'})).toBe(true);expect(discountNeedsReview({status:'Applied',message:'ok'})).toBe(false);});
});
