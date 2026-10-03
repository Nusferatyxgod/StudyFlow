import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'
export default defineConfig({
  plugins: [react()],
  server: { proxy: { '/api/public': 'http://localhost:5103', '/api/auth': 'http://localhost:5104', '/api/catalog': 'http://localhost:5101', '/api/planning': 'http://localhost:5102' } },
})
