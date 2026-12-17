import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import App from './App.jsx'
import './styles.css'
import { applyScheme, savedScheme } from './scheme.js'

// The colour scheme picked in this browser, before the first paint.
applyScheme(savedScheme())

createRoot(document.getElementById('root')).render(<StrictMode><App /></StrictMode>)
