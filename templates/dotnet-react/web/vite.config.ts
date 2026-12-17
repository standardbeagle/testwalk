import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// The API runs on 5080 in development (dotnet run --project src/Orders.Api --urls http://localhost:5080).
export default defineConfig({ plugins: [react()], server: { proxy: { '/orders': 'http://localhost:5080' } } });
