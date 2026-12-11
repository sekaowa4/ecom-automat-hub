import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import {readFileSync} from 'node:fs';
const version=readFileSync(new URL('../server/Repricing.Api.csproj',import.meta.url),'utf8').match(/<Version>([^<]+)<\/Version>/)?.[1];
if(!version)throw new Error('Workbench version missing from Repricing.Api.csproj');
export default defineConfig({define:{__WORKBENCH_VERSION__:JSON.stringify(version)},plugins:[react()],build:{outDir:'../server/wwwroot',emptyOutDir:true},server:{proxy:{'/api':{target:'http://127.0.0.1:5188',changeOrigin:true}}}});
